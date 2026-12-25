using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Ltx;

public sealed record Project(string Id, string Name, string? MainFileId);

public sealed record Item(string Id, string ProjectId, string Path, string Kind, long Size); // Kind: "text", "binary", "folder"

public sealed record DeletedItem(string Id, string Path, string Kind, long DeletedAt);

public sealed record DeletedProject(string Id, string Name, long DeletedAt);

public sealed class StoreException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Projects, folders and files in the database. Deleting only marks rows. Every change is
/// one BEGIN IMMEDIATE transaction, so writers take turns and a failed change leaves no trace.
/// </summary>
public sealed class ProjectStore(Db db, TimeProvider clock)
{
    public const long MaxFileBytes = 20 * 1024 * 1024;
    public const long MaxProjectBytes = 300L * 1024 * 1024;

    internal const int LongestText = 2_000_000;
    private const int MostItems = 2000;
    private const int LongestName = 100; // as in ItemPath
    private const int LongestPath = 200;

    private const string MainTex = """
        \documentclass{article}
        \usepackage{amsmath,graphicx,hyperref}
        \title{New document}
        \author{}
        \begin{document}
        \maketitle
        \section{Introduction}
        Start writing here.
        \end{document}

        """;

    private const string ClaudeMd = """
        # Rules of this project
        - The PDF is built with Tectonic (XeTeX). Turkish letters can be typed directly.
        - Write one sentence per line, so that two people rarely change the same line.
        - Change only what was asked for. Build the PDF after a change and fix new errors.

        """;

    private const string SelectProjects = """
        SELECT p.id, p.name, i.id, i.path, i.kind FROM projects p
        LEFT JOIN items i ON i.id = p.main_file_id AND i.deleted_at IS NULL
        WHERE p.deleted_at IS NULL
        """;

    private const string SelectItems = "SELECT id, project_id, path, kind, size FROM items ";

    /// <summary>The project id, after the commit.</summary>
    public event Action<string>? TreeChanged;

    public IReadOnlyList<Project> Projects() => Read(connection =>
        Query(connection, SelectProjects + " ORDER BY p.name_key", ReadProject));

    public Project GetProject(string id) => Read(connection => LivingProject(connection, id));

    public Project CreateProject(string name)
    {
        var clean = ItemPath.CleanName(name);
        return Write(connection =>
        {
            CheckProjectName(connection, clean, null);
            var id = NewId();
            Execute(
                connection,
                "INSERT INTO projects(id, name, name_key, created_at) VALUES($id, $name, $key, $now)",
                ("$id", id), ("$name", clean), ("$key", ItemPath.Key(clean)), ("$now", Now()));
            var main = InsertText(connection, id, "main.tex", Lines(MainTex));
            InsertText(connection, id, "CLAUDE.md", Lines(ClaudeMd));
            Execute(connection, "UPDATE projects SET main_file_id = $main WHERE id = $id", ("$main", main), ("$id", id));
            return LivingProject(connection, id);
        });
    }

    /// <summary>Throws if no new project can have this name.</summary>
    internal void CheckNewProjectName(string name)
    {
        var clean = ItemPath.CleanName(name);
        Read(connection =>
        {
            CheckProjectName(connection, clean, null);
            return clean;
        });
    }

    /// <summary>
    /// A new project with everything that fill adds, all in one transaction. fill gets a way to add an item:
    /// its path, then the data of a binary file or the text of a text file, neither for a folder; the answer is
    /// the id. It returns the id of the main file, or null. The folders around a path must be added before it.
    /// </summary>
    internal Project Import(string name, Func<Func<string, byte[]?, string?, string>, string?> fill)
    {
        var clean = ItemPath.CleanName(name);
        return Write(connection =>
        {
            CheckProjectName(connection, clean, null);
            var id = NewId();
            Execute(
                connection,
                "INSERT INTO projects(id, name, name_key, created_at) VALUES($id, $name, $key, $now)",
                ("$id", id), ("$name", clean), ("$key", ItemPath.Key(clean)), ("$now", Now()));
            var count = 0;
            var rules = false;
            var main = fill((path, data, text) =>
            {
                CheckCount(++count);
                rules |= ItemPath.Key(path) == ItemPath.Key("CLAUDE.md");
                return text is not null ? InsertText(connection, id, path, text)
                    : data is not null ? InsertBinary(connection, id, path, data)
                    : InsertItem(connection, id, path, "folder", 0);
            });
            if (!rules && count < MostItems)
            {
                InsertText(connection, id, "CLAUDE.md", Lines(ClaudeMd));
            }

            if (main is not null)
            {
                Execute(
                    connection,
                    "UPDATE projects SET main_file_id = $main WHERE id = $id",
                    ("$main", main), ("$id", id));
            }

            return LivingProject(connection, id);
        });
    }

    public void RenameProject(string id, string name)
    {
        var clean = ItemPath.CleanName(name);
        Write(connection =>
        {
            LivingProject(connection, id);
            CheckProjectName(connection, clean, id);
            Execute(
                connection,
                "UPDATE projects SET name = $name, name_key = $key WHERE id = $id",
                ("$name", clean), ("$key", ItemPath.Key(clean)), ("$id", id));
            return id;
        });
        TreeChanged?.Invoke(id);
    }

    public void DeleteProject(string id)
    {
        Write(connection =>
        {
            LivingProject(connection, id);
            Execute(connection, "UPDATE projects SET deleted_at = $now WHERE id = $id", ("$now", Now()), ("$id", id));
            return id;
        });
        TreeChanged?.Invoke(id);
    }

    public IReadOnlyList<DeletedProject> DeletedProjects() => Read(connection => Query(
        connection,
        "SELECT id, name, deleted_at FROM projects WHERE deleted_at IS NOT NULL ORDER BY deleted_at DESC, name_key",
        row => new DeletedProject(row.GetString(0), row.GetString(1), row.GetInt64(2))));

    public Project RestoreProject(string id)
    {
        var project = Write(connection =>
        {
            var name = Query(
                connection,
                "SELECT name FROM projects WHERE id = $id AND deleted_at IS NOT NULL",
                row => row.GetString(0),
                ("$id", id)).SingleOrDefault() ?? throw NotFound();
            var free = name;
            for (var number = 1; ProjectNameTaken(connection, free, id); number++)
            {
                free = ItemPath.CleanName(Shortened(name, Suffix(number), "", LongestName));
            }

            Execute(
                connection,
                "UPDATE projects SET name = $name, name_key = $key, deleted_at = NULL WHERE id = $id",
                ("$name", free), ("$key", ItemPath.Key(free)), ("$id", id));
            return LivingProject(connection, id);
        });
        TreeChanged?.Invoke(id);
        return project;
    }

    public void SetMainFile(string projectId, string itemId)
    {
        Write(connection =>
        {
            LivingProject(connection, projectId);
            var item = LivingItem(connection, itemId);
            if (item.ProjectId != projectId)
            {
                throw NotFound();
            }

            if (!CanBeMainFile(item.Path, item.Kind))
            {
                throw BadRequest();
            }

            if (LivingProject(connection, projectId).MainFileId != itemId)
            {
                Execute(
                    connection,
                    "UPDATE projects SET main_file_id = $item WHERE id = $id",
                    ("$item", itemId), ("$id", projectId));
                NoteChange(connection, projectId);
            }

            return itemId;
        });
        TreeChanged?.Invoke(projectId);
    }

    public IReadOnlyList<Item> Items(string projectId) => Read(connection =>
    {
        LivingProject(connection, projectId);
        return LivingItems(connection, projectId).Values.OrderBy(item => item.Path, StringComparer.Ordinal).ToList();
    });

    public Item Get(string itemId) => Read(connection => LivingItem(connection, itemId));

    public Item? Find(string projectId, string path)
    {
        string key;
        try
        {
            key = ItemPath.Key(ItemPath.Clean(path));
        }
        catch (StoreException)
        {
            return null; // No item can have such a path.
        }

        return Read(connection => Query(
            connection,
            SelectItems + """
                WHERE project_id = $project AND path_key = $key AND deleted_at IS NULL
                AND EXISTS(SELECT 1 FROM projects WHERE id = $project AND deleted_at IS NULL)
                """,
            ReadItem,
            ("$project", projectId), ("$key", key)).SingleOrDefault());
    }

    public Item CreateFolder(string projectId, string path) => Create(projectId, path, null);

    public Item CreateText(string projectId, string path, string text) => Create(projectId, path, Lines(text));

    public Item Move(string itemId, string newPath)
    {
        var clean = ItemPath.Clean(newPath);
        var moved = Write(connection =>
        {
            var item = LivingItem(connection, itemId);
            var oldKey = ItemPath.Key(item.Path);
            if (item.Kind == "folder" && IsBelow(ItemPath.Key(clean), oldKey))
            {
                throw BadRequest();
            }

            var living = LivingItems(connection, item.ProjectId);
            var inside = living.Where(pair => IsBelow(pair.Key, oldKey)).Select(pair => pair.Value).ToList();
            var (parent, name, missing) = Parents(living, clean);
            var target = parent + name;
            if (living.TryGetValue(ItemPath.Key(target), out var other) && other.Id != itemId)
            {
                throw Taken();
            }

            CheckCount(living.Count + missing.Count);
            var changes = inside.Prepend(item)
                .Select(one => one with { Path = ItemPath.Clean(target + one.Path[item.Path.Length..]) })
                .ToList();
            InsertFolders(connection, item.ProjectId, missing);
            foreach (var change in changes)
            {
                Execute(
                    connection,
                    "UPDATE items SET path = $path, path_key = $key WHERE id = $id",
                    ("$path", change.Path), ("$key", ItemPath.Key(change.Path)), ("$id", change.Id));
            }

            NoteChange(connection, item.ProjectId);
            return changes[0];
        });
        TreeChanged?.Invoke(moved.ProjectId);
        return moved;
    }

    public void Delete(string itemId)
    {
        var projectId = Write(connection =>
        {
            var item = LivingItem(connection, itemId);
            var key = ItemPath.Key(item.Path);
            var inside = LivingItems(connection, item.ProjectId)
                .Where(pair => IsBelow(pair.Key, key))
                .Select(pair => pair.Value);
            MarkDeleted(connection, itemId, inside.Prepend(item));

            return item.ProjectId;
        });
        TreeChanged?.Invoke(projectId);
    }

    public IReadOnlyList<DeletedItem> Deleted(string projectId) => Read(connection =>
    {
        LivingProject(connection, projectId);
        return Query(
            connection,
            """
            SELECT id, path, kind, deleted_at FROM items
            WHERE project_id = $project AND deleted_at IS NOT NULL AND deleted_with = id
            ORDER BY deleted_at DESC, path
            """,
            row => new DeletedItem(row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3)),
            ("$project", projectId));
    });

    public Item Restore(string itemId)
    {
        var restored = Write(connection =>
        {
            var top = Query(
                connection,
                SelectItems + """
                    WHERE id = $id AND deleted_at IS NOT NULL AND deleted_with = id
                    AND project_id IN (SELECT id FROM projects WHERE deleted_at IS NULL)
                    """,
                ReadItem,
                ("$id", itemId)).SingleOrDefault() ?? throw NotFound();
            var group = Query(
                connection,
                SelectItems + "WHERE project_id = $project AND deleted_with = $top AND deleted_at IS NOT NULL",
                ReadItem,
                ("$project", top.ProjectId), ("$top", itemId));
            var living = LivingItems(connection, top.ProjectId);
            var (parent, name, missing) = Parents(living, top.Path);
            CheckCount(living.Count + missing.Count + group.Count);

            // The suffix goes before the ending of a file; a dot at the start is not an ending.
            var dot = top.Kind == "folder" ? -1 : name.LastIndexOf('.');
            var cut = dot > 0 ? dot : name.Length;
            // The new name must leave room for the path of everything inside a folder.
            var inside = group.Max(one => one.Path.Length) - top.Path.Length;
            var room = Math.Min(LongestName, LongestPath - parent.Length - inside);
            var target = parent + name;
            for (var number = 1; living.ContainsKey(ItemPath.Key(target)); number++)
            {
                target = ItemPath.Clean(parent + Shortened(name[..cut], Suffix(number), name[cut..], room));
            }

            var changes = group
                .Select(one => one with { Path = ItemPath.Clean(target + one.Path[top.Path.Length..]) })
                .ToList();
            InsertFolders(connection, top.ProjectId, missing);
            foreach (var change in changes)
            {
                Execute(
                    connection,
                    """
                    UPDATE items SET path = $path, path_key = $key, deleted_at = NULL, deleted_with = NULL
                    WHERE id = $id
                    """,
                    ("$path", change.Path), ("$key", ItemPath.Key(change.Path)), ("$id", change.Id));
            }

            NoteChange(connection, top.ProjectId);
            return changes.Single(change => change.Id == itemId);
        });
        TreeChanged?.Invoke(restored.ProjectId);
        return restored;
    }

    public Item CreateBinary(string projectId, string path, byte[] data)
    {
        var clean = ItemPath.Clean(path);
        CheckFileSize(data);
        return AddFile(projectId, clean, data, null, replace: false);
    }

    /// <summary>Stores a file from outside, as text if it is one. Replacing deletes the old file.</summary>
    public Item Upload(string projectId, string path, byte[] data, bool replace)
    {
        var clean = ItemPath.Clean(path);
        CheckFileSize(data);
        return AddFile(projectId, clean, data, FileKind.TryText(clean, data, out var text) ? text : null, replace);
    }

    public byte[] ReadBytes(string itemId) => Read(connection =>
    {
        if (LivingItem(connection, itemId).Kind != "binary")
        {
            throw BadRequest();
        }

        return BytesOf(connection, itemId);
    });

    /// <summary>
    /// Hands every living item of a project to the action, with its bytes unless it is a folder,
    /// all from one view of the data and one file at a time. Returns the name of the project.
    /// </summary>
    internal string Export(string projectId, Action<IReadOnlyList<Item>, Item, byte[]?> add) => Read(connection =>
    {
        var project = LivingProject(connection, projectId);
        var items = LivingItems(connection, projectId).Values
            .OrderBy(item => item.Path, StringComparer.Ordinal)
            .ToList();
        foreach (var item in items)
        {
            add(items, item, item.Kind switch
            {
                "text" => Encoding.UTF8.GetBytes(TextOf(connection, item.Id)),
                "binary" => BytesOf(connection, item.Id),
                _ => null,
            });
        }

        return project.Name;
    });

    /// <summary>
    /// True if after that time an item was created, deleted, moved or restored, another main file was
    /// chosen, or a change of a text stored.
    /// </summary>
    internal bool ChangedSince(string projectId, long at) => Read(connection => Query(
        connection,
        """
        SELECT EXISTS(SELECT 1 FROM items WHERE project_id = $project AND (created_at > $at OR deleted_at > $at))
        OR EXISTS(SELECT 1 FROM updates u JOIN items i ON i.id = u.item_id WHERE i.project_id = $project AND u.at > $at)
        OR EXISTS(SELECT 1 FROM settings WHERE key = $key AND CAST(value AS INTEGER) > $at)
        """,
        row => row.GetInt64(0) != 0,
        ("$project", projectId), ("$key", ChangeKey(projectId)), ("$at", at)).Single());

    internal static StoreException FileTooLarge() => new("too_large", "A file can have at most 20 MB.");

    internal static StoreException TooManyItems() =>
        new("too_large", "A project can hold at most 2,000 files and folders.");

    /// <summary>The text with "\n" as the only line ending.</summary>
    internal static string NormalizeLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>A text file if there is a text, otherwise a binary file with the data.</summary>
    private Item AddFile(string projectId, string clean, byte[] data, string? text, bool replace)
    {
        var created = Write(connection =>
        {
            LivingProject(connection, projectId);
            var living = LivingItems(connection, projectId);
            var (parent, name, missing) = Parents(living, clean);
            var target = parent + name;
            // A replaced file no longer counts as an item. A folder is never replaced.
            if (living.Remove(ItemPath.Key(target), out var old) && (!replace || old.Kind == "folder"))
            {
                throw Taken();
            }

            CheckCount(living.Count + missing.Count + 1);
            CheckRoom(connection, projectId, text is null ? data.Length : Encoding.UTF8.GetByteCount(text));
            if (old is not null)
            {
                MarkDeleted(connection, old.Id, [old]);
            }

            InsertFolders(connection, projectId, missing);
            var id = text is null
                ? InsertBinary(connection, projectId, target, data)
                : InsertText(connection, projectId, target, text);
            if (old is not null)
            {
                Execute(
                    connection,
                    "UPDATE projects SET main_file_id = $item WHERE id = $id AND main_file_id = $old",
                    ("$item", id), ("$id", projectId), ("$old", old.Id));
            }

            return LivingItem(connection, id);
        });
        TreeChanged?.Invoke(projectId);
        return created;
    }

    private void MarkDeleted(SqliteConnection connection, string top, IEnumerable<Item> items)
    {
        var now = Now();
        foreach (var item in items)
        {
            Execute(
                connection,
                "UPDATE items SET deleted_at = $now, deleted_with = $top WHERE id = $id",
                ("$now", now), ("$top", top), ("$id", item.Id));
        }
    }

    private static string TextOf(SqliteConnection connection, string itemId) => Query(
        connection,
        "SELECT text FROM snapshots WHERE item_id = $id ORDER BY version DESC LIMIT 1",
        row => row.GetString(0),
        ("$id", itemId)).Single();

    private static byte[] BytesOf(SqliteConnection connection, string itemId) => Query(
        connection,
        "SELECT data FROM blobs WHERE item_id = $id",
        row => row.GetFieldValue<byte[]>(0),
        ("$id", itemId)).Single();

    private string InsertBinary(SqliteConnection connection, string projectId, string path, byte[] data)
    {
        var id = InsertItem(connection, projectId, path, "binary", data.Length);
        Execute(connection, "INSERT INTO blobs(item_id, data) VALUES($id, $data)", ("$id", id), ("$data", data));
        return id;
    }

    /// <summary>Creates a text file, or a folder if there is no text.</summary>
    private Item Create(string projectId, string path, string? text)
    {
        var clean = ItemPath.Clean(path);
        var created = Write(connection =>
        {
            LivingProject(connection, projectId);
            var living = LivingItems(connection, projectId);
            var (parent, name, missing) = Parents(living, clean);
            var target = parent + name;
            if (living.ContainsKey(ItemPath.Key(target)))
            {
                throw Taken();
            }

            CheckCount(living.Count + missing.Count + 1);
            if (text is not null)
            {
                CheckRoom(connection, projectId, Encoding.UTF8.GetByteCount(text));
            }

            InsertFolders(connection, projectId, missing);
            var id = text is null
                ? InsertItem(connection, projectId, target, "folder", 0)
                : InsertText(connection, projectId, target, text);
            return LivingItem(connection, id);
        });
        TreeChanged?.Invoke(projectId);
        return created;
    }

    /// <summary>
    /// The folders above a path: their path ending in "/" with the spelling of those that exist,
    /// the last part of the path, and the folders that still have to be created.
    /// </summary>
    private static (string Parent, string Name, List<string> Missing) Parents(
        Dictionary<string, Item> living, string path)
    {
        var parts = path.Split('/');
        var missing = new List<string>();
        var parent = "";
        foreach (var part in parts[..^1])
        {
            var folder = parent + part;
            if (living.TryGetValue(ItemPath.Key(folder), out var existing))
            {
                folder = existing.Kind == "folder" ? existing.Path : throw Taken();
            }
            else
            {
                missing.Add(folder);
            }

            parent = folder + "/";
        }

        return (parent, parts[^1], missing);
    }

    private void InsertFolders(SqliteConnection connection, string projectId, List<string> paths)
    {
        foreach (var path in paths)
        {
            InsertItem(connection, projectId, path, "folder", 0);
        }
    }

    private string InsertItem(SqliteConnection connection, string projectId, string path, string kind, long size)
    {
        var id = NewId();
        Execute(
            connection,
            """
            INSERT INTO items(id, project_id, path, path_key, kind, size, created_at)
            VALUES($id, $project, $path, $key, $kind, $size, $now)
            """,
            ("$id", id), ("$project", projectId), ("$path", path), ("$key", ItemPath.Key(path)),
            ("$kind", kind), ("$size", size), ("$now", Now()));
        return id;
    }

    private string InsertText(SqliteConnection connection, string projectId, string path, string text)
    {
        var id = InsertItem(connection, projectId, path, "text", Encoding.UTF8.GetByteCount(text));
        Execute(
            connection,
            "INSERT INTO snapshots(item_id, version, text) VALUES($id, 0, $text)",
            ("$id", id), ("$text", text));
        return id;
    }

    /// <summary>The text as it is stored, with "\n" as the only line ending.</summary>
    private static string Lines(string text)
    {
        var lines = NormalizeLines(text);
        if (lines.Length > LongestText)
        {
            throw new StoreException("too_large", "A text can have at most 2,000,000 characters.");
        }

        return lines.Contains('\0') || !ItemPath.IsWellFormed(lines) ? throw BadRequest() : lines;
    }

    private static void CheckFileSize(byte[] data)
    {
        if (data.Length > MaxFileBytes)
        {
            throw FileTooLarge();
        }
    }

    /// <summary>Throws if a file of this size does not fit into the project any more.</summary>
    private static void CheckRoom(SqliteConnection connection, string projectId, long size)
    {
        // Deleted files count too, because they still use the disk.
        var used = Query(
            connection,
            "SELECT COALESCE(SUM(size), 0) FROM items WHERE project_id = $project",
            row => row.GetInt64(0),
            ("$project", projectId)).Single();
        if (used + size > MaxProjectBytes)
        {
            throw new StoreException("too_large", "A project can hold at most 300 MB, deleted files included.");
        }
    }

    private static string ChangeKey(string projectId) => $"changed:{projectId}";

    /// <summary>Remembers the time of a change of the tree that leaves no time in the items.</summary>
    private void NoteChange(SqliteConnection connection, string projectId) => Execute(
        connection,
        "INSERT INTO settings(key, value) VALUES($key, $value) "
        + "ON CONFLICT(key) DO UPDATE SET value = excluded.value",
        ("$key", ChangeKey(projectId)), ("$value", Now().ToString(CultureInfo.InvariantCulture)));

    internal static void CheckCount(int items)
    {
        if (items > MostItems)
        {
            throw TooManyItems();
        }
    }

    private static void CheckProjectName(SqliteConnection connection, string name, string? ownId)
    {
        if (ProjectNameTaken(connection, name, ownId))
        {
            throw Taken();
        }
    }

    private static bool ProjectNameTaken(SqliteConnection connection, string name, string? ownId) => Query(
        connection,
        "SELECT id FROM projects WHERE name_key = $key AND deleted_at IS NULL",
        row => row.GetString(0),
        ("$key", ItemPath.Key(name))).Any(id => id != ownId);

    private static Project LivingProject(SqliteConnection connection, string id) =>
        Query(connection, SelectProjects + " AND p.id = $id", ReadProject, ("$id", id)).SingleOrDefault()
        ?? throw NotFound();

    private static Item LivingItem(SqliteConnection connection, string id) => Query(
        connection,
        SelectItems + """
            WHERE id = $id AND deleted_at IS NULL
            AND project_id IN (SELECT id FROM projects WHERE deleted_at IS NULL)
            """,
        ReadItem,
        ("$id", id)).SingleOrDefault() ?? throw NotFound();

    /// <summary>The living items of a project by the key of their path.</summary>
    private static Dictionary<string, Item> LivingItems(SqliteConnection connection, string projectId) => Query(
        connection,
        SelectItems + "WHERE project_id = $project AND deleted_at IS NULL",
        ReadItem,
        ("$project", projectId)).ToDictionary(item => ItemPath.Key(item.Path), StringComparer.Ordinal);

    private static Project ReadProject(SqliteDataReader row)
    {
        var main = !row.IsDBNull(2) && CanBeMainFile(row.GetString(3), row.GetString(4)) ? row.GetString(2) : null;
        return new Project(row.GetString(0), row.GetString(1), main);
    }

    private static Item ReadItem(SqliteDataReader row) =>
        new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetInt64(4));

    private static bool CanBeMainFile(string path, string kind) =>
        kind == "text" && !path.Contains('/') && path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase);

    private static bool IsBelow(string key, string folderKey) =>
        key.StartsWith(folderKey + "/", StringComparison.Ordinal);

    private static string Suffix(int number) => number == 1 ? " (restored)" : $" (restored {number})";

    /// <summary>
    /// stem + suffix + ending, with the stem cut as much as needed to have at most room characters.
    /// Never cuts a surrogate pair in two.
    /// </summary>
    private static string Shortened(string stem, string suffix, string ending, int room)
    {
        var length = Math.Clamp(room - suffix.Length - ending.Length, 0, stem.Length);
        if (length > 0 && length < stem.Length && char.IsHighSurrogate(stem[length - 1]))
        {
            length--;
        }

        return stem[..length] + suffix + ending;
    }

    private static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    private long Now() => clock.GetUtcNow().ToUnixTimeMilliseconds();

    private T Read<T>(Func<SqliteConnection, T> action)
    {
        using var connection = db.Open();
        using var transaction = connection.BeginTransaction(deferred: true); // one view of the data
        return action(connection);
    }

    private T Write<T>(Func<SqliteConnection, T> action)
    {
        using var connection = db.Open();
        try
        {
            using var transaction = connection.BeginTransaction(deferred: false); // BEGIN IMMEDIATE
            var result = action(connection);
            transaction.Commit();
            return result;
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            throw Taken(); // a unique index
        }
    }

    // A command of a connection belongs to its current transaction by itself.
    private static SqliteCommand Command(
        SqliteConnection connection, string sql, (string Name, object Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }

    private static void Execute(SqliteConnection connection, string sql, params (string Name, object Value)[] values)
    {
        using var command = Command(connection, sql, values);
        command.ExecuteNonQuery();
    }

    private static List<T> Query<T>(
        SqliteConnection connection,
        string sql,
        Func<SqliteDataReader, T> read,
        params (string Name, object Value)[] values)
    {
        using var command = Command(connection, sql, values);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    private static StoreException NotFound() => new("not_found", "Not found. It may have been deleted.");

    private static StoreException Taken() => new("taken", "This name is already used.");

    private static StoreException BadRequest() => new("bad_request", "The request could not be read.");
}
