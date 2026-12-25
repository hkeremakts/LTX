using Microsoft.Data.Sqlite;

namespace Ltx;

public sealed class Db(AppPaths paths)
{
    private static readonly string[] Migrations = // later tasks append, never edit
    [
        """
        CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE sessions(hash TEXT PRIMARY KEY, created_at INTEGER NOT NULL, used_at INTEGER NOT NULL, ended_at INTEGER);
        CREATE TABLE attempts(id INTEGER PRIMARY KEY, key TEXT NOT NULL, in_total INTEGER NOT NULL, at INTEGER NOT NULL);
        """,
        """
        CREATE TABLE projects(id TEXT PRIMARY KEY, name TEXT NOT NULL, name_key TEXT NOT NULL, main_file_id TEXT,
          created_at INTEGER NOT NULL, deleted_at INTEGER);
        CREATE UNIQUE INDEX projects_name ON projects(name_key) WHERE deleted_at IS NULL;
        CREATE TABLE items(id TEXT PRIMARY KEY, project_id TEXT NOT NULL REFERENCES projects(id), path TEXT NOT NULL,
          path_key TEXT NOT NULL, kind TEXT NOT NULL, size INTEGER NOT NULL, created_at INTEGER NOT NULL,
          deleted_at INTEGER, deleted_with TEXT);
        CREATE UNIQUE INDEX items_path ON items(project_id, path_key) WHERE deleted_at IS NULL;
        CREATE TABLE snapshots(item_id TEXT NOT NULL REFERENCES items(id), version INTEGER NOT NULL, text TEXT NOT NULL,
          PRIMARY KEY(item_id, version));
        """,
        """
        CREATE TABLE blobs(item_id TEXT PRIMARY KEY REFERENCES items(id), data BLOB NOT NULL);
        """,
        """
        CREATE TABLE updates(item_id TEXT NOT NULL REFERENCES items(id), version INTEGER NOT NULL, client_id TEXT NOT NULL,
          author TEXT NOT NULL, at INTEGER NOT NULL, changes TEXT NOT NULL, PRIMARY KEY(item_id, version)) WITHOUT ROWID;
        CREATE TABLE revisions(id INTEGER PRIMARY KEY, item_id TEXT NOT NULL REFERENCES items(id), author TEXT NOT NULL,
          source TEXT NOT NULL, from_version INTEGER NOT NULL, to_version INTEGER NOT NULL,
          started_at INTEGER NOT NULL, ended_at INTEGER NOT NULL);
        CREATE INDEX revisions_item ON revisions(item_id, id);
        """,
        """
        CREATE TABLE claude_keys(id TEXT PRIMARY KEY, hash TEXT NOT NULL UNIQUE, name TEXT NOT NULL, created_at INTEGER NOT NULL, used_at INTEGER);
        """,
    ];

    private readonly Lock _gate = new();
    private bool _migrated;

    /// <summary>Returns an open connection. The first one creates and migrates the database.</summary>
    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.Database,
            DefaultTimeout = 5,
            ForeignKeys = true,
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL");
            lock (_gate)
            {
                if (!_migrated)
                {
                    Migrate(connection);
                    _migrated = true;
                }
            }

            return connection;
        }
        catch
        {
            SqliteConnection.ClearPool(connection); // a later try must open the file again
            connection.Dispose();
            throw;
        }
    }

    private static void Migrate(SqliteConnection connection)
    {
        while (UserVersion(connection) < Migrations.Length)
        {
            using var transaction = connection.BeginTransaction(deferred: false); // BEGIN IMMEDIATE
            // Read again: another process may have applied it while this one waited.
            var version = UserVersion(connection, transaction);
            if (version < Migrations.Length)
            {
                Execute(connection, Migrations[version], transaction);
                Execute(connection, $"PRAGMA user_version = {version + 1}", transaction);
            }

            transaction.Commit();
        }

        if (UserVersion(connection) > Migrations.Length)
        {
            throw new StartException("newer_database");
        }
    }

    private static long UserVersion(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        return (long)command.ExecuteScalar()!;
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
