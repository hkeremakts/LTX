using System.ComponentModel;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Ltx.Tests;

public sealed class ErrorTests
{
    [Fact]
    public void Note_of_a_SQLite_error_has_the_SQLite_code()
    {
        var note = ErrorNote.From(new SqliteException("secret text", 14), 123);

        Assert.Equal(new ErrorNote(123, "SqliteException", 14, null), note);
    }

    [Fact]
    public void Note_of_a_Win32_error_has_the_Win32_code()
    {
        var note = ErrorNote.From(new Win32Exception(5), 1);

        Assert.Equal(5, note.Code);
        Assert.Equal("Win32Exception", note.Type);
    }

    [Fact]
    public void Note_of_another_error_has_the_HResult()
    {
        var error = new IOException("secret text");

        Assert.Equal(error.HResult, ErrorNote.From(error, 1).Code);
    }

    [Fact]
    public void Note_names_the_method_in_Ltx_where_the_error_came_from()
    {
        var folder = Directory.CreateTempSubdirectory("ltx-note-").FullName;
        try
        {
            var paths = new AppPaths(folder, "fixed", "dev");
            File.WriteAllText(paths.Database, new string('x', 4096));

            var error = Assert.Throws<SqliteException>(() => new Db(paths).Open().Dispose());
            var note = ErrorNote.From(error, 1);

            Assert.StartsWith("Ltx.Db", note.Method);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Recent_errors_are_listed_newest_first_with_the_time_of_the_clock()
    {
        var clock = new FakeTimeProvider();
        using var errors = new RecentErrors(clock);
        var logger = errors.CreateLogger("any");

        logger.LogError(new IOException(), "first");
        var first = clock.GetUtcNow().ToUnixTimeMilliseconds();
        clock.Advance(TimeSpan.FromSeconds(1));
        logger.LogCritical(new TimeoutException(), "second");

        Assert.Equal(["TimeoutException", "IOException"], errors.List().Select(note => note.Type));
        Assert.Equal([first + 1000, first], errors.List().Select(note => note.At));
    }

    [Fact]
    public void Only_errors_with_an_exception_are_noted()
    {
        using var errors = new RecentErrors(new FakeTimeProvider());
        var logger = errors.CreateLogger("any");

        logger.LogWarning(new IOException(), "only a warning");
        logger.LogError("no exception");

        Assert.Empty(errors.List());
    }

    [Fact]
    public void Only_the_last_20_errors_are_kept()
    {
        var clock = new FakeTimeProvider();
        using var errors = new RecentErrors(clock);
        var logger = errors.CreateLogger("any");
        var start = clock.GetUtcNow().ToUnixTimeMilliseconds();

        for (var i = 0; i < 25; i++)
        {
            logger.LogError(new IOException(), "error");
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        var expected = Enumerable.Range(5, 20).Reverse().Select(i => start + i);
        Assert.Equal(expected, errors.List().Select(note => note.At));
    }

    [Fact]
    public void Errors_logged_by_the_app_reach_the_recent_errors()
    {
        using var app = new TestApp();

        app.Services.GetRequiredService<ILogger<ErrorTests>>().LogError(new TimeoutException(), "test");

        Assert.Contains(app.Services.GetRequiredService<RecentErrors>().List(), note => note.Type == "TimeoutException");
    }

    [Fact]
    public void The_app_logs_warnings_and_worse_only()
    {
        using var app = new TestApp();
        var logger = app.Services.GetRequiredService<ILogger<ErrorTests>>();

        Assert.True(logger.IsEnabled(LogLevel.Warning), "Warnings must be logged.");
        Assert.False(logger.IsEnabled(LogLevel.Information), "Information must not be logged.");
    }
}
