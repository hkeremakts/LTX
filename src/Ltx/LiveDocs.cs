using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Ltx;

public sealed record DocState(long Version, string Text);

/// <summary>One change of one browser. Changes is the JSON of a CodeMirror ChangeSet.</summary>
public sealed record Update(string ClientId, string Author, string Changes);

public sealed record DocChanged(string ItemId, long FromVersion, IReadOnlyList<Update> Updates);

public enum PushResult
{
    Accepted,
    Stale,
    Rejected,
    Closed,
}

/// <summary>
/// The texts of the files with their versions. The memory only repeats the database: another
/// process may write too, so the database decides.
/// </summary>
public sealed class LiveDocs(Db db, ProjectStore store, TimeProvider clock)
{
    private const int MostUpdates = 500;
    private const int SnapshotEvery = 500;
    private const long RevisionPause = 2 * 60 * 1000;
    private const long RevisionLength = 10 * 60 * 1000;

    private readonly ConcurrentDictionary<string, Doc> _docs = new(StringComparer.Ordinal);

    /// <summary>Raised inside the lock of the file, in version order.</summary>
    public event Action<DocChanged>? Changed;

    private enum Stored
    {
        Done,
        Behind,
        Gone,
    }

    public DocState Read(string itemId)
    {
        var doc = Find(itemId);
        lock (doc.Gate)
        {
            CheckText(itemId);
            Refresh(itemId, doc);
            return new DocState(doc.Version, doc.Text);
        }
    }

    public void Open(string itemId, long? since, Action<DocState, IReadOnlyList<Update>> send)
    {
        var doc = Find(itemId);
        lock (doc.Gate)
        {
            CheckText(itemId);
            Refresh(itemId, doc);
            if (since < 0 || since > doc.Version)
            {
                throw BadRequest();
            }

            IReadOnlyList<Update> updates = [];
            if (since is long from && from < doc.Version)
            {
                using var connection = db.Open();
                updates = UpdatesAfter(connection, itemId, from);
            }

            send(new DocState(doc.Version, doc.Text), updates);
        }
    }

    /// <summary>Looks at the newest state inside the lock of the file, so no change passes meanwhile.</summary>
    public void Look(string itemId, Action<DocState> look)
    {
        var doc = Find(itemId);
        lock (doc.Gate)
        {
            CheckText(itemId);
            Refresh(itemId, doc);
            look(new DocState(doc.Version, doc.Text));
        }
    }

    /// <summary>A separate push gets its own entry in the history.</summary>
    public PushResult Push(string itemId, long version, IReadOnlyList<Update> updates, bool separate = false)
    {
        try
        {
            var doc = Find(itemId);
            lock (doc.Gate)
            {
                CheckText(itemId);
                var behind = Refresh(itemId, doc);
                if (updates.Count is 0 or > MostUpdates)
                {
                    return PushResult.Rejected;
                }

                if (version < 0 || version > doc.Version)
                {
                    return PushResult.Rejected;
                }

                if (behind || version < doc.Version)
                {
                    return PushResult.Stale;
                }

                var text = doc.Text;
                try
                {
                    foreach (var update in updates)
                    {
                        text = TextChange.Apply(text, update.Changes);
                    }
                }
                catch (FormatException)
                {
                    return PushResult.Rejected;
                }

                // Only a revision of the source "person" is ever extended.
                switch (Store(itemId, doc.Version, [.. updates], text, separate ? "undo" : "person"))
                {
                    case Stored.Gone:
                        return PushResult.Closed;
                    case Stored.Behind:
                        Refresh(itemId, doc);
                        return PushResult.Stale;
                    default:
                        Commit(itemId, doc, [.. updates], text);
                        return PushResult.Accepted;
                }
            }
        }
        catch (StoreException)
        {
            return PushResult.Closed; // unknown, deleted or not a text file
        }
    }

    /// <summary>A change made by the server itself. The edit is asked again if the text was behind.</summary>
    public DocState Edit(string itemId, string author, Func<string, TextEdit> edit)
    {
        var doc = Find(itemId);
        lock (doc.Gate)
        {
            while (true)
            {
                CheckText(itemId);
                Refresh(itemId, doc);
                var changes = TextChange.FromEdit(doc.Text, edit(doc.Text));
                var text = TextChange.Apply(doc.Text, changes);
                if (text == doc.Text)
                {
                    return new DocState(doc.Version, doc.Text);
                }

                Update[] updates = [new("server", author, changes)];
                var stored = Store(itemId, doc.Version, updates, text, "claude");
                if (stored == Stored.Gone)
                {
                    throw new StoreException("not_found", "Not found. It may have been deleted.");
                }

                if (stored == Stored.Done)
                {
                    Commit(itemId, doc, updates, text);
                    return new DocState(doc.Version, doc.Text);
                }
            }
        }
    }

    /// <summary>Only a living text file gets an entry.</summary>
    private Doc Find(string itemId)
    {
        CheckText(itemId);
        return _docs.GetOrAdd(itemId, _ => new Doc());
    }

    private void CheckText(string itemId)
    {
        if (store.Get(itemId).Kind != "text")
        {
            throw BadRequest();
        }
    }

    private void Commit(string itemId, Doc doc, Update[] updates, string text)
    {
        var from = doc.Version;
        doc.Version = from + updates.Length;
        doc.Text = text;
        Changed?.Invoke(new DocChanged(itemId, from, updates));
    }

    /// <summary>
    /// Brings the memory up to the database. True if an already loaded file was behind;
    /// Changed has then been raised for what was missing.
    /// </summary>
    private bool Refresh(string itemId, Doc doc)
    {
        using var connection = db.Open();
        using var transaction = connection.BeginTransaction(deferred: true); // one view of the data
        var loaded = doc.Loaded;
        var version = doc.Version;
        var text = doc.Text;
        if (!loaded)
        {
            using var command = connection.Command(
                "SELECT version, text FROM snapshots WHERE item_id = $id ORDER BY version DESC LIMIT 1",
                ("$id", itemId));
            using var row = command.ExecuteReader();
            if (!row.Read())
            {
                throw new InvalidOperationException("A text file has no snapshot.");
            }

            version = row.GetInt64(0);
            text = row.GetString(1);
        }

        var missing = UpdatesAfter(connection, itemId, version);
        foreach (var update in missing)
        {
            text = TextChange.Apply(text, update.Changes);
        }

        var from = version;
        doc.Version = version + missing.Count;
        doc.Text = text;
        doc.Loaded = true;
        if (!loaded || missing.Count == 0)
        {
            return false;
        }

        Changed?.Invoke(new DocChanged(itemId, from, missing));
        return true;
    }

    private static List<Update> UpdatesAfter(SqliteConnection connection, string itemId, long version)
    {
        using var command = connection.Command(
            "SELECT client_id, author, changes FROM updates WHERE item_id = $id AND version > $version ORDER BY version",
            ("$id", itemId), ("$version", version));
        using var reader = command.ExecuteReader();
        var updates = new List<Update>();
        while (reader.Read())
        {
            updates.Add(new Update(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return updates;
    }

    /// <summary>The update rows, the revision and a due snapshot, all or nothing.</summary>
    private Stored Store(string itemId, long version, Update[] updates, string text, string source)
    {
        using var connection = db.Open();
        using var transaction = connection.BeginTransaction(deferred: false); // BEGIN IMMEDIATE
        var living = connection.Command(
            """
            SELECT 1 FROM items i JOIN projects p ON p.id = i.project_id
            WHERE i.id = $id AND i.deleted_at IS NULL AND p.deleted_at IS NULL
            """,
            ("$id", itemId)).Value();
        if (living is null)
        {
            return Stored.Gone;
        }

        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var next = version;
        try
        {
            foreach (var update in updates)
            {
                connection.Command(
                    """
                    INSERT INTO updates(item_id, version, client_id, author, at, changes)
                    VALUES($id, $version, $client, $author, $at, $changes)
                    """,
                    ("$id", itemId), ("$version", ++next), ("$client", update.ClientId),
                    ("$author", update.Author), ("$at", now), ("$changes", update.Changes)).Run();
            }
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            return Stored.Behind; // another process has stored this version
        }

        StoreRevision(connection, itemId, updates[0].Author, source, version, next, now);
        if (next / SnapshotEvery > version / SnapshotEvery)
        {
            connection.Command(
                "INSERT INTO snapshots(item_id, version, text) VALUES($id, $version, $text)",
                ("$id", itemId), ("$version", next), ("$text", text)).Run();
        }

        transaction.Commit();
        return Stored.Done;
    }

    private static void StoreRevision(
        SqliteConnection connection, string itemId, string author, string source, long from, long to, long now)
    {
        if (source == "person")
        {
            var newest = connection.Command(
                """
                SELECT CASE WHEN author = $author AND source = 'person'
                  AND $now - ended_at < $pause AND $now - started_at < $length THEN id END
                FROM revisions WHERE item_id = $id ORDER BY id DESC LIMIT 1
                """,
                ("$id", itemId), ("$author", author), ("$now", now),
                ("$pause", RevisionPause), ("$length", RevisionLength)).Value();
            if (newest is long id)
            {
                connection.Command(
                    "UPDATE revisions SET to_version = $to, ended_at = $now WHERE id = $id",
                    ("$to", to), ("$now", now), ("$id", id)).Run();
                return;
            }
        }

        connection.Command(
            """
            INSERT INTO revisions(item_id, author, source, from_version, to_version, started_at, ended_at)
            VALUES($id, $author, $source, $from, $to, $now, $now)
            """,
            ("$id", itemId), ("$author", author), ("$source", source),
            ("$from", from), ("$to", to), ("$now", now)).Run();
    }

    private static StoreException BadRequest() => new("bad_request", "The request could not be read.");

    private sealed class Doc
    {
        public Lock Gate { get; } = new();

        public bool Loaded { get; set; }

        public long Version { get; set; }

        public string Text { get; set; } = "";
    }
}
