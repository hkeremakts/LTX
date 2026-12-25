using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Ltx;

/// <summary>Makes a daily backup of the database, then removes what was deleted long ago.</summary>
/// <remarks>
/// Db and AppPaths are resolved when they are first used: the app also starts when its data folder
/// cannot be used.
/// </remarks>
public sealed class Upkeep : BackgroundService
{
    public const int KeepDeletedDays = 30;
    public const int KeepBackups = 3;

    private const int KeepSessionDays = 90;
    private const int KeepLogDays = 14;
    private const int OldBackupDays = 3;
    private const string Key = "upkeep";
    private const string Prefix = "ltx-";
    private const string Ending = ".db";
    private const string DayFormat = "yyyy-MM-dd";

    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Look = TimeSpan.FromHours(1);
    private static readonly TimeSpan Every = TimeSpan.FromHours(24);
    private static readonly TimeSpan Retry = TimeSpan.FromHours(1);

    private readonly IServiceProvider _services;
    private readonly Startup _startup;
    private readonly TimeProvider _clock;
    private readonly ILogger<Upkeep> _log;

    public Upkeep(IServiceProvider services, Startup startup, TimeProvider clock, ILogger<Upkeep> log)
    {
        _services = services;
        _startup = startup;
        _clock = clock;
        _log = log;
        FreeSpace = ReadFreeSpace;
    }

    /// <summary>Free bytes on the disk of DataDir, null if it cannot be read.</summary>
    public Func<long?> FreeSpace { get; set; }

    private AppPaths Paths => _services.GetRequiredService<AppPaths>();

    private Db Db => _services.GetRequiredService<Db>();

    /// <summary>Runs if the last run is 24 hours old or more. True if it ran.</summary>
    public bool RunIfDue()
    {
        if (Claim() is not DateTimeOffset now)
        {
            return false;
        }

        try
        {
            if (!Backup(now))
            {
                _log.LogWarning("Too little free disk space for a backup, so nothing was cleared.");
                TryAgainSoon(now);
                return true;
            }
        }
        catch (Exception error)
        {
            _log.LogError(error, "The backup failed, so nothing was cleared.");
            TryAgainSoon(now);
            return true;
        }

        Try(() => ClearDeleted(now), "Clearing deleted data failed.");
        Try(() => ClearSessions(now), "Clearing old sessions failed.");
        Try(() => ClearLogs(now), "Clearing old log files failed.");
        return true;
    }

    /// <summary>"ok", "old" or "none", by the date in the name of the newest backup.</summary>
    internal static string BackupState(string folder, DateTimeOffset now)
    {
        try
        {
            var newest = Backups(folder).Select(backup => (DateOnly?)backup.Day).Max();
            if (newest is null)
            {
                return "none";
            }

            var age = DateOnly.FromDateTime(now.UtcDateTime).DayNumber - newest.Value.DayNumber;
            return age > OldBackupDays ? "old" : "ok";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "none";
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // An exception that leaves this method stops the host.
        try
        {
            await _startup.Ready.WaitAsync(stoppingToken);
            await Task.Delay(FirstRun, _clock, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                Try(() => RunIfDue(), "The upkeep failed.");
                await Task.Delay(Look, _clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The app stops.
        }
        catch (Exception error)
        {
            _log.LogError(error, "The upkeep stopped.");
        }
    }

    private static string Text(DateTimeOffset time) =>
        time.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>The files named ltx-yyyy-MM-dd.db, none if the folder is missing.</summary>
    private static List<(string File, DateOnly Day)> Backups(string folder)
    {
        var found = new List<(string File, DateOnly Day)>();
        if (!Directory.Exists(folder))
        {
            return found;
        }

        foreach (var file in Directory.GetFiles(folder))
        {
            var name = Path.GetFileName(file);
            if (name.Length == Prefix.Length + DayFormat.Length + Ending.Length
                && name.StartsWith(Prefix, StringComparison.Ordinal)
                && name.EndsWith(Ending, StringComparison.Ordinal)
                && DateOnly.TryParseExact(
                    name.AsSpan(Prefix.Length, DayFormat.Length),
                    DayFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var day))
            {
                found.Add((file, day));
            }
        }

        return found;
    }

    private void Try(Action action, string failure)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            _log.LogError(error, "{Failure}", failure);
        }
    }

    /// <summary>
    /// Notes this run as the last one if it is due, so that only one process works. Returns the time
    /// of the run, or null if it is not due.
    /// </summary>
    private DateTimeOffset? Claim()
    {
        using var connection = Db.Open();
        using var transaction = connection.BeginTransaction(deferred: false); // BEGIN IMMEDIATE

        // Read the clock only now. A time read before the wait for the lock can be older than the
        // claim of the process that held it, which would then look like a clock that was set back.
        var now = _clock.GetUtcNow();

        // A last run in the future means the clock was set back. It must not block.
        using var command = connection.Command(
            """
            INSERT INTO settings(key, value) VALUES($key, $now)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            WHERE CAST(settings.value AS INTEGER) <= $due OR CAST(settings.value AS INTEGER) > $latest
            """,
            ("$key", Key),
            ("$now", Text(now)),
            ("$due", (now - Every).ToUnixTimeMilliseconds()),
            ("$latest", now.ToUnixTimeMilliseconds()));
        var claimed = command.ExecuteNonQuery() == 1;
        transaction.Commit();
        return claimed ? now : null;
    }

    private void TryAgainSoon(DateTimeOffset now) => Try(
        () =>
        {
            using var connection = Db.Open();
            connection.Command(
                "UPDATE settings SET value = $value WHERE key = $key AND value = $claim",
                ("$value", Text(now - Every + Retry)), ("$key", Key), ("$claim", Text(now))).Run();
        },
        "The next try of the backup could not be noted.");

    private long? ReadFreeSpace()
    {
        try
        {
            return new DriveInfo(Path.GetFullPath(Paths.DataDir)).AvailableFreeSpace;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>False if there is too little free disk space for a backup.</summary>
    private bool Backup(DateTimeOffset now)
    {
        var folder = Paths.Backups;
        Directory.CreateDirectory(folder);
        foreach (var leftover in Directory.GetFiles(folder, Prefix + "*.tmp*"))
        {
            Try(() => File.Delete(leftover), "A temporary backup file could not be deleted.");
        }

        var temporary = Path.Combine(folder, Prefix + Guid.NewGuid().ToString("N") + ".tmp");
        var target = Path.Combine(
            folder, Prefix + now.UtcDateTime.ToString(DayFormat, CultureInfo.InvariantCulture) + Ending);
        try
        {
            using (var connection = Db.Open())
            {
                var size = (long)connection.Command("PRAGMA page_count").Value()!
                    * (long)connection.Command("PRAGMA page_size").Value()!;
                if (FreeSpace() is long free && free / 2 < size)
                {
                    return false;
                }

                connection.Command("VACUUM INTO $file", ("$file", temporary)).Run();
            }

            Check(temporary);
            using (var written = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                written.Flush(true); // on the disk before it takes the place of an older backup
            }

            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                Try(() => File.Delete(temporary), "A temporary backup file could not be deleted.");
            }
        }

        var older = Backups(folder)
            .Where(backup => Path.GetFileName(backup.File) != Path.GetFileName(target))
            .OrderByDescending(backup => backup.Day)
            .Skip(KeepBackups - 1);
        foreach (var (file, _) in older)
        {
            Try(() => File.Delete(file), "An old backup could not be deleted.");
        }

        return true;
    }

    private static void Check(string file)
    {
        // Without pooling the file is closed at once and can be renamed.
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();
        if (connection.Command("PRAGMA quick_check").Value() is not "ok")
        {
            throw new IOException("The new backup is damaged.");
        }
    }

    private void ClearDeleted(DateTimeOffset now)
    {
        var cutoff = now.AddDays(-KeepDeletedDays).ToUnixTimeMilliseconds();
        using var connection = Db.Open();
        var projects = new List<string>();
        using (var command = connection.Command(
            """
            SELECT id FROM projects
            WHERE deleted_at < $cutoff OR id IN (SELECT project_id FROM items WHERE deleted_at < $cutoff)
            """,
            ("$cutoff", cutoff)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                projects.Add(reader.GetString(0));
            }
        }

        foreach (var project in projects)
        {
            Try(() => ClearProject(connection, project, cutoff), "A project could not be cleared.");
        }
    }

    /// <summary>
    /// Removes the old deleted items of a project, or all of it if it was deleted long ago. Every
    /// statement checks deleted_at inside the transaction, because someone may restore right now.
    /// </summary>
    private void ClearProject(SqliteConnection connection, string projectId, long cutoff)
    {
        using var transaction = connection.BeginTransaction(deferred: false); // BEGIN IMMEDIATE
        var whole = connection.Command(
            "SELECT 1 FROM projects WHERE id = $project AND deleted_at < $cutoff",
            ("$project", projectId), ("$cutoff", cutoff)).Value() is not null;

        const string Gone = """
            SELECT id FROM items WHERE project_id = $project AND (deleted_at < $cutoff
              OR project_id IN (SELECT id FROM projects WHERE id = $project AND deleted_at < $cutoff))
            """;
        foreach (var table in new[] { "blobs", "snapshots", "updates", "revisions" })
        {
            connection.Command(
                $"DELETE FROM {table} WHERE item_id IN ({Gone})",
                ("$project", projectId), ("$cutoff", cutoff)).Run();
        }

        connection.Command(
            $"DELETE FROM items WHERE id IN ({Gone})", ("$project", projectId), ("$cutoff", cutoff)).Run();

        if (whole)
        {
            connection.Command("DELETE FROM settings WHERE key = $key", ("$key", "build:" + projectId)).Run();
            connection.Command("DELETE FROM projects WHERE id = $project", ("$project", projectId)).Run();

            // Before the commit: if the PDF cannot be deleted, the next run tries the project again.
            var pdf = Path.Combine(Paths.Pdfs, projectId + ".pdf");
            if (File.Exists(pdf))
            {
                File.Delete(pdf);
            }
        }

        transaction.Commit();
    }

    private void ClearSessions(DateTimeOffset now)
    {
        using var connection = Db.Open();
        connection.Command(
            "DELETE FROM sessions WHERE used_at < $cutoff",
            ("$cutoff", now.AddDays(-KeepSessionDays).ToUnixTimeMilliseconds())).Run();
    }

    private void ClearLogs(DateTimeOffset now)
    {
        var folder = Paths.Logs;
        if (folder is null || !Directory.Exists(folder))
        {
            return;
        }

        var cutoff = now.UtcDateTime.AddDays(-KeepLogDays);
        foreach (var file in Directory.GetFiles(folder, "stdout*.log"))
        {
            Try(
                () =>
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                },
                "An old log file could not be deleted.");
        }
    }
}
