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
