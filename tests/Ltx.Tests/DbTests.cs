using Microsoft.Data.Sqlite;

namespace Ltx.Tests;

public sealed class DbTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ltx-db-").FullName;

    private AppPaths Paths => new(_folder, "fixed", "dev");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Fact]
    public void Open_creates_the_database_and_returns_an_open_connection()
    {
        using var connection = new Db(Paths).Open();

        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
        Assert.True(File.Exists(Paths.Database), "ltx.db must be in the data folder.");
    }

    [Fact]
    public void Every_connection_has_the_settings_of_the_spec()
    {
        var db = new Db(Paths);
        using var first = db.Open();
        using var second = db.Open();

        foreach (var connection in new[] { first, second })
        {
            Assert.Equal("wal", Scalar(connection, "PRAGMA journal_mode"));
            Assert.Equal(2L, Scalar(connection, "PRAGMA synchronous")); // FULL
            Assert.Equal(1L, Scalar(connection, "PRAGMA foreign_keys"));
            Assert.Equal(5, connection.DefaultTimeout);
        }
    }

    [Fact]
    public void Database_of_a_newer_app_is_refused()
    {
        using (var newer = new SqliteConnection($"Data Source={Paths.Database};Pooling=False"))
        {
            newer.Open();
            Scalar(newer, "PRAGMA user_version = 1000");
        }

        var error = Assert.Throws<StartException>(() => new Db(Paths).Open().Dispose());

        Assert.Equal("newer_database", error.Reason);
    }

    [Fact]
    public async Task Two_Db_objects_can_open_the_same_new_database_at_once()
    {
        using var together = new Barrier(2);

        long Start()
        {
            var db = new Db(Paths);
            together.SignalAndWait(TimeSpan.FromSeconds(10));
            using var connection = db.Open();
            return (long)Scalar(connection, "PRAGMA user_version")!;
        }

        var versions = await Task.WhenAll(Task.Run(Start), Task.Run(Start));

        Assert.Equal(versions[0], versions[1]);
    }
}
