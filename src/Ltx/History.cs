using Microsoft.Data.Sqlite;

namespace Ltx;

/// <summary>One entry of the history: versions FromVersion+1 … ToVersion of one author.</summary>
public sealed record Revision(
    long Id, string Author, string Source, long FromVersion, long ToVersion, long StartedAt, long EndedAt);

/// <summary>The text at From and the updates From+1 … Version.</summary>
public sealed record Changes(long From, string Text, long Version, IReadOnlyList<Update> Updates);

/// <summary>Reads what was stored. Nothing is changed here.</summary>
public sealed class History(Db db, ProjectStore store)
{
    /// <summary>Newest first; before is a revision id, exclusive.</summary>
    public IReadOnlyList<Revision> List(string itemId, long? before, int count)
    {
        CheckText(itemId);
        using var connection = db.Open();
        using var command = connection.Command(
            """
            SELECT id, author, source, from_version, to_version, started_at, ended_at FROM revisions
            WHERE item_id = $id AND ($before IS NULL OR id < $before) ORDER BY id DESC LIMIT $count
            """,
            ("$id", itemId), ("$before", (object?)before ?? DBNull.Value), ("$count", count));
        using var reader = command.ExecuteReader();
        var revisions = new List<Revision>();
        while (reader.Read())
        {
            revisions.Add(new Revision(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6)));
        }

        return revisions;
    }

    public Changes Since(string itemId, long from)
    {
        CheckText(itemId);
        using var connection = db.Open();
        using var transaction = connection.BeginTransaction(deferred: true); // one view of the data
        var (snapshot, text) = Snapshot(connection, itemId, from);
        using var command = connection.Command(
            """
            SELECT version, client_id, author, changes FROM updates
            WHERE item_id = $id AND version > $version ORDER BY version
            """,
            ("$id", itemId), ("$version", snapshot));
        using var reader = command.ExecuteReader();
        var version = snapshot;
        var updates = new List<Update>();
        while (reader.Read())
        {
            version = reader.GetInt64(0);
            if (version <= from)
            {
                text = TextChange.Apply(text, reader.GetString(3));
            }
            else
            {
                updates.Add(new Update(reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
        }

        // A version above the current one is never reached.
        return from <= version ? new Changes(from, text, version, updates) : throw BadRequest();
    }

    /// <summary>The newest snapshot that is not after the version. A negative version has none.</summary>
    private static (long Version, string Text) Snapshot(SqliteConnection connection, string itemId, long version)
    {
        using var command = connection.Command(
            """
            SELECT version, text FROM snapshots
            WHERE item_id = $id AND version <= $version ORDER BY version DESC LIMIT 1
            """,
            ("$id", itemId), ("$version", version));
        using var row = command.ExecuteReader();
        return row.Read() ? (row.GetInt64(0), row.GetString(1)) : throw BadRequest();
    }

    private void CheckText(string itemId)
    {
        if (store.Get(itemId).Kind != "text")
        {
            throw BadRequest();
        }
    }

    private static StoreException BadRequest() => new("bad_request", "The request could not be read.");
}
