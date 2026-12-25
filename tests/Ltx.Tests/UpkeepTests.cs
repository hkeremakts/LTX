using System.Globalization;
using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ltx.Tests;

/// <summary>Daily backup and clearing. The timer of the app is off unless a test turns it on.</summary>
public sealed class UpkeepTests : IDisposable
{
    private static readonly TimeSpan Month = TimeSpan.FromDays(30);
    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);

    private readonly TestApp _app = new() { BackgroundUpkeep = false };

    public void Dispose() => _app.Dispose();

    private Upkeep Upkeep => _app.Services.GetRequiredService<Upkeep>();

    private ProjectStore Store => _app.Services.GetRequiredService<ProjectStore>();

    private LiveDocs Docs => _app.Services.GetRequiredService<LiveDocs>();

    private string Backups => Path.Combine(_app.DataDir, "backups");

    private string Today => Name(0);

    private string Name(int daysAgo) =>
        "ltx-" + _app.Clock.GetUtcNow().AddDays(-daysAgo).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".db";

    private string[] BackupNames() => Directory.Exists(Backups)
        ? Directory.GetFiles(Backups).Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal).ToArray()
        : [];

    private void PutBackup(string name)
    {
        Directory.CreateDirectory(Backups);
        File.WriteAllText(Path.Combine(Backups, name), "x");
    }

    private void Pass(TimeSpan time) => _app.Clock.Advance(time);

    private long Count(string table, string column, string id) =>
        (long)_app.Sql($"SELECT count(*) FROM {table} WHERE {column} = '{id}'")!;

    private object? InBackup(string name, string sql)
    {
        using var connection = new SqliteConnection(
            $"Data Source={Path.Combine(Backups, name)};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    /// <summary>A text file with a change, so that it has updates and a revision.</summary>
    private Item Text(Project project, string path, string text = "first")
    {
        var item = Store.CreateText(project.Id, path, text);
        Docs.Edit(item.Id, "Ayşe", old => new TextEdit(old.Length, 0, " more"));
        return item;
    }

    private void AssertGone(Item item)
    {
        foreach (var table in new[] { "snapshots", "updates", "revisions", "blobs" })
        {
            Assert.True(Count(table, "item_id", item.Id) == 0, $"Rows of a cleared item are left in {table}.");
        }

        Assert.True(Count("items", "id", item.Id) == 0, $"The item {item.Path} should have been cleared.");
    }

    private void AssertKept(Item item) =>
        Assert.True(Count("items", "id", item.Id) == 1, $"The item {item.Path} must not be cleared.");

    /// <summary>Moves the clock in steps, with real time for the timer, until the condition holds.</summary>
    private static async Task StepUntil(TestApp app, TimeSpan step, Func<bool> done, string failure)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            app.Clock.Advance(step);
            await Task.Delay(50);
        }

        Assert.True(done(), failure);
    }

    // Rule 1: when it runs

    [Fact]
    public void Runs_when_it_never_ran()
    {
        Assert.True(Upkeep.RunIfDue(), "The first RunIfDue must run.");
        Assert.Equal([Today], BackupNames());
    }

    [Fact]
    public void Second_call_returns_false()
    {
        Assert.True(Upkeep.RunIfDue());

        Assert.False(Upkeep.RunIfDue(), "RunIfDue twice: the second call must return false.");
    }

    [Fact]
    public void Due_again_after_exactly_24_hours_and_not_before()
    {
        Assert.True(Upkeep.RunIfDue());

        Pass(TimeSpan.FromHours(24) - Millisecond);
        Assert.False(Upkeep.RunIfDue(), "Not due 1 ms before 24 hours.");

        Pass(Millisecond);
        Assert.True(Upkeep.RunIfDue(), "Due 24 hours after the last run.");
    }

    [Fact]
    public void Time_of_the_last_run_survives_a_restart()
    {
        Assert.True(Upkeep.RunIfDue());

        using var again = new TestApp(_app);

        Assert.False(
            again.Services.GetRequiredService<Upkeep>().RunIfDue(),
            "After a restart the last run must still count: keep it in settings, key 'upkeep'.");
        Assert.Equal(1L, again.Sql("SELECT count(*) FROM settings WHERE key = 'upkeep'"));
    }

    [Fact]
    public async Task Timer_runs_2_minutes_after_the_start_and_not_before()
    {
        using var app = new TestApp();
        var backups = Path.Combine(app.DataDir, "backups");
        bool Made() => Directory.Exists(backups) && Directory.GetFiles(backups, "ltx-*.db").Length > 0;
        _ = app.Services;
        await Task.Delay(500);

        app.Clock.Advance(TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1));
        await Task.Delay(500);
        Assert.False(Made(), "No run before 2 minutes have passed.");

        app.Clock.Advance(TimeSpan.FromSeconds(1));
        await StepUntil(app, TimeSpan.Zero, Made, "The app must call RunIfDue 2 minutes after the start.");
    }

    [Fact]
    public async Task Timer_looks_again_every_hour()
    {
        using var app = new TestApp();
        var backups = Path.Combine(app.DataDir, "backups");
        int Made() => Directory.Exists(backups) ? Directory.GetFiles(backups, "ltx-*.db").Length : 0;
        _ = app.Services;
        await Task.Delay(500);
        await StepUntil(app, TimeSpan.FromMinutes(1), () => Made() == 1, "The first run did not happen.");

        await StepUntil(
            app, TimeSpan.FromHours(1), () => Made() >= 2, "A day later the hourly call must make the next backup.");
    }

    [Fact]
    public async Task Timer_waits_for_a_good_start()
    {
        using var app = new TestApp();
        Directory.Delete(app.DataDir);
        File.WriteAllText(app.DataDir, "");
        var client = app.CreateClient();
        await Task.Delay(500);
        app.Clock.Advance(TimeSpan.FromHours(3));
        await Task.Delay(300);
        File.Delete(app.DataDir);
        Directory.CreateDirectory(app.DataDir);

        await client.GetAsync("/api/health"); // tries the start again
        Assert.Equal("ok", app.Services.GetRequiredService<Startup>().Report.State);

        var backups = Path.Combine(app.DataDir, "backups");
        await StepUntil(
            app,
            TimeSpan.FromMinutes(1),
            () => Directory.Exists(backups) && Directory.GetFiles(backups, "ltx-*.db").Length > 0,
            "After a late start the upkeep must still run.");
    }

    // Rule 2: the claim

    [Fact]
    public void Of_several_processes_at_once_only_one_works()
    {
        var startup = _app.Services.GetRequiredService<Startup>();
        var log = _app.Services.GetRequiredService<ILogger<Upkeep>>();
        for (var round = 0; round < 5; round++)
        {
            using var together = new Barrier(6);
            var ran = 0;
            var threads = Enumerable.Range(0, 6).Select(_ => new Thread(() =>
            {
                var upkeep = new Upkeep(_app.Services, startup, _app.Clock, log);
                together.SignalAndWait();
                if (upkeep.RunIfDue())
                {
                    Interlocked.Increment(ref ran);
                }
            })).ToList();
            threads.ForEach(thread => thread.Start());
            threads.ForEach(thread => thread.Join());

            Assert.True(ran == 1, $"Exactly one of the calls at the same time may run, but {ran} ran.");
            Pass(TimeSpan.FromHours(24));
        }
    }

    // Rules 2 and 3: a failed backup

    [Fact]
    public void Failed_backup_clears_nothing_and_is_tried_again_one_hour_later()
    {
        var project = Store.CreateProject("Paper");
        var item = Text(project, "old.tex");
        Store.Delete(item.Id);
        Pass(Month + Month);
        File.WriteAllText(Backups, "a file where the folder should be");

        Upkeep.RunIfDue(); // must not throw

        AssertKept(item);
        Assert.Equal(1, Count("snapshots", "item_id", item.Id));
        Assert.NotEmpty(_app.Logged);
        File.Delete(Backups);
        Pass(TimeSpan.FromMinutes(59));
        Assert.False(Upkeep.RunIfDue(), "After a failed backup the next try is one hour later, not sooner.");
        Pass(TimeSpan.FromMinutes(1));
        Assert.True(Upkeep.RunIfDue(), "After a failed backup the next try is one hour later.");
        AssertGone(item);
    }

    [Fact]
    public void Backup_is_made_before_clearing()
    {
        var project = Store.CreateProject("Paper");
        var item = Text(project, "old.tex");
        Store.Delete(item.Id);
        Pass(Month + Month);

        Assert.True(Upkeep.RunIfDue());

        AssertGone(item);
        Assert.Equal(1L, InBackup(Today, $"SELECT count(*) FROM items WHERE id = '{item.Id}'"));
    }

    // Rule 4: the backup

    [Fact]
    public void Backup_is_a_complete_and_sound_copy_named_after_the_day()
    {
        var project = Store.CreateProject("Paper");
        var item = Text(project, "a.tex");
        Pass(TimeSpan.FromDays(40));

        Upkeep.RunIfDue();

        Assert.Equal(["ltx-2000-02-10.db"], BackupNames());
        Assert.Equal("ok", InBackup("ltx-2000-02-10.db", "PRAGMA quick_check"));
        Assert.Equal(_app.Sql("PRAGMA user_version"), InBackup("ltx-2000-02-10.db", "PRAGMA user_version"));
        Assert.Equal(1L, InBackup("ltx-2000-02-10.db", $"SELECT count(*) FROM updates WHERE item_id = '{item.Id}'"));
    }

    [Fact]
    public void Empty_database_gives_a_valid_backup()
    {
        Upkeep.RunIfDue();

        Assert.Equal("ok", InBackup(Today, "PRAGMA quick_check"));
        Assert.Equal(0L, InBackup(Today, "SELECT count(*) FROM projects"));
    }

    [Fact]
    public void Only_the_3_newest_backups_are_kept()
    {
        for (var day = 1; day <= 4; day++)
        {
            PutBackup(Name(day * 10));
        }

        var kept = new[] { Name(20), Name(10), Today };

        Upkeep.RunIfDue();

        Assert.Equal(kept, BackupNames());
    }

    [Fact]
    public void Daily_runs_leave_the_last_3_days()
    {
        for (var day = 0; day < 5; day++)
        {
            Assert.True(Upkeep.RunIfDue());
            Pass(TimeSpan.FromDays(1));
        }

        Assert.Equal([Name(3), Name(2), Name(1)], BackupNames());
    }

    [Fact]
    public void Backup_just_made_is_never_deleted()
    {
        PutBackup(Name(-10));
        PutBackup(Name(-20));
        PutBackup(Name(-30));

        Upkeep.RunIfDue();

        Assert.Contains(Today, BackupNames());
        Assert.Equal(3, BackupNames().Length);
    }

    [Fact]
    public void Other_files_in_the_backup_folder_stay()
    {
        string[] others = ["ltx-1999-1-1.db", "ltx-1999-01-01.db.bak", "ltx-old.db", "ltx.db", "notes.txt"];
        foreach (var other in others)
        {
            PutBackup(other);
        }

        for (var day = 1; day <= 4; day++)
        {
            PutBackup(Name(day));
        }

        var expected = others.Concat([Name(2), Name(1), Today]).Order(StringComparer.Ordinal).ToArray();

        Upkeep.RunIfDue();

        Assert.Equal(expected, BackupNames());
    }

    [Fact]
    public void Leftover_temporary_files_are_removed()
    {
        PutBackup("ltx-0123abcd.tmp");

        Upkeep.RunIfDue();

        Assert.Equal([Today], BackupNames());
    }

    [Fact]
    public void Missing_backup_folder_is_created()
    {
        Assert.False(Directory.Exists(Backups));

        Upkeep.RunIfDue();

        Assert.True(File.Exists(Path.Combine(Backups, Today)), "The backups folder must be created.");
    }

    [Fact]
    public void Typing_during_the_backup_works()
    {
        var project = Store.CreateProject("Paper");
        var item = Text(project, "a.tex");
        Store.CreateBinary(project.Id, "big.bin", new byte[15 * 1024 * 1024]);
        using var stop = new CancellationTokenSource();
        Exception? failure = null;
        var typed = 0;
        var typist = new Thread(() =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    Docs.Edit(item.Id, "Ayşe", old => new TextEdit(old.Length, 0, "x"));
                    Interlocked.Increment(ref typed);
                    Thread.Sleep(1);
                }
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        typist.Start();

        var ran = Upkeep.RunIfDue();

        stop.Cancel();
        typist.Join();
        Assert.Null(failure);
        Assert.True(ran);
        Assert.True(typed > 0);
        Assert.Equal("ok", InBackup(Today, "PRAGMA quick_check"));
    }

    // Rule 5: free space

    [Fact]
    public void Too_little_free_space_means_no_backup_and_no_clearing_but_a_warning()
    {
        var project = Store.CreateProject("Paper");
        var item = Text(project, "old.tex");
        Store.Delete(item.Id);
        Pass(Month + Month);
        var size = new FileInfo(Path.Combine(_app.DataDir, "ltx.db")).Length;
        Upkeep.FreeSpace = () => size;
        var logged = _app.Logged.Count;

        Upkeep.RunIfDue();

        Assert.Empty(BackupNames());
        AssertKept(item);
        Assert.True(_app.Logged.Count > logged, "Too little free space must be logged as a warning.");
        Upkeep.FreeSpace = () => long.MaxValue;
        Pass(TimeSpan.FromHours(1));
        Assert.True(Upkeep.RunIfDue(), "Too little space counts as a failed backup: try again one hour later.");
        AssertGone(item);
    }

    [Fact]
    public void Free_space_that_cannot_be_read_does_not_stop_the_run()
    {
        Upkeep.FreeSpace = () => null;

        Upkeep.RunIfDue();

        Assert.Equal([Today], BackupNames());
    }

    // Rules 6 and 7: clearing

    [Fact]
    public void Item_deleted_exactly_30_days_ago_stays_and_1_ms_later_goes()
    {
        var project = Store.CreateProject("Paper");
        var older = Text(project, "older.tex");
        var younger = Text(project, "younger.tex");
        Store.Delete(older.Id);
        Pass(Millisecond);
        Store.Delete(younger.Id);
        Pass(Month);

        Upkeep.RunIfDue();

        AssertGone(older);
        AssertKept(younger);
        Assert.Equal(younger.Id, Store.Restore(younger.Id).Id);
    }

    [Fact]
    public void Deleted_folder_goes_with_all_its_files()
    {
        var project = Store.CreateProject("Paper");
        var text = Text(project, "chapters/one.tex");
        var picture = Store.CreateBinary(project.Id, "chapters/a.png", [1, 2, 3]);
        var folder = Store.Items(project.Id).Single(item => item.Path == "chapters");
        Store.Delete(folder.Id);
        Pass(Month + Millisecond);

        Upkeep.RunIfDue();

        AssertGone(folder);
        AssertGone(text);
        AssertGone(picture);
    }

    [Fact]
    public void Living_files_keep_everything_including_their_history()
    {
        var project = Store.CreateProject("Paper");
        var item = Text(project, "a.tex");
        var picture = Store.CreateBinary(project.Id, "a.png", [1, 2, 3]);
        Pass(TimeSpan.FromDays(400));

        Upkeep.RunIfDue();

        Assert.Equal("first more", Docs.Read(item.Id).Text);
        Assert.Equal(1, Count("updates", "item_id", item.Id));
        Assert.Equal(1, Count("revisions", "item_id", item.Id));
        Assert.Equal(1, Count("snapshots", "item_id", item.Id));
        Assert.Equal([1, 2, 3], Store.ReadBytes(picture.Id));
    }

    [Fact]
    public void Project_deleted_more_than_30_days_ago_goes_with_everything_PDF_and_build_result()
    {
        var project = Store.CreateProject("Old");
        var living = Text(project, "living.tex");
        var deleted = Text(project, "deleted.tex");
        var picture = Store.CreateBinary(project.Id, "a.png", [1]);
        Store.Delete(deleted.Id);
        var other = Store.CreateProject("Other");
        var pdfs = Directory.CreateDirectory(Path.Combine(_app.DataDir, "pdf")).FullName;
        foreach (var one in new[] { project, other })
        {
            File.WriteAllText(Path.Combine(pdfs, one.Id + ".pdf"), "%PDF");
            _app.Sql($"INSERT INTO settings(key, value) VALUES('build:{one.Id}', '{{}}')");
        }

        Store.DeleteProject(project.Id);
        Pass(Month + Millisecond);

        Upkeep.RunIfDue();

        AssertGone(living);
        AssertGone(deleted);
        AssertGone(picture);
        Assert.Equal(0, Count("items", "project_id", project.Id));
        Assert.Equal(0, Count("projects", "id", project.Id));
        Assert.Equal(0, Count("settings", "key", "build:" + project.Id));
        Assert.False(File.Exists(Path.Combine(pdfs, project.Id + ".pdf")), "The PDF of a cleared project stays.");
        Assert.Equal(1, Count("projects", "id", other.Id));
        Assert.Equal(1, Count("settings", "key", "build:" + other.Id));
        Assert.True(File.Exists(Path.Combine(pdfs, other.Id + ".pdf")), "The PDF of a living project was removed.");
    }

    [Fact]
    public void Project_deleted_exactly_30_days_ago_stays_complete()
    {
        var project = Store.CreateProject("Paper");
        var item = Text(project, "a.tex");
        Store.DeleteProject(project.Id);
        Pass(Month);

        Upkeep.RunIfDue();

        Store.RestoreProject(project.Id);
        Assert.Equal("first more", Docs.Read(item.Id).Text);
    }

    [Fact]
    public void A_project_is_cleared_completely_or_not_at_all_and_the_log_names_no_documents()
    {
        const string Secret = "VerySecretName";
        var project = Store.CreateProject(Secret + "Project");
        var item = Text(project, Secret + ".tex", Secret + " content");
        Store.DeleteProject(project.Id);
        Pass(Month + Month);
        _app.Sql(
            $"CREATE TRIGGER refuse BEFORE DELETE ON items WHEN old.project_id = '{project.Id}' "
            + "BEGIN SELECT RAISE(ABORT, 'refused by the test'); END");
        var logged = _app.Logged.Count;

        Upkeep.RunIfDue(); // must not throw

        AssertKept(item);
        Assert.Equal(1, Count("projects", "id", project.Id));
        Assert.Equal(1, Count("snapshots", "item_id", item.Id));
        Assert.Equal(1, Count("updates", "item_id", item.Id));
        Assert.Equal(1, Count("revisions", "item_id", item.Id));
        Assert.True(_app.Logged.Count > logged, "An error while clearing must be logged.");
        Assert.DoesNotContain(_app.Logged, line => line.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public void Restore_against_clearing_gives_a_complete_item_or_not_found()
    {
        var project = Store.CreateProject("Paper");
        var items = Enumerable.Range(0, 40).Select(number => Text(project, $"f{number}.tex")).ToList();
        items.ForEach(item => Store.Delete(item.Id));
        var projects = Enumerable.Range(0, 10).Select(number => Store.CreateProject($"P{number}")).ToList();
        projects.ForEach(one => Store.DeleteProject(one.Id));
        Pass(Month + Millisecond);
        var restored = new HashSet<string>();
        using var together = new Barrier(2);
        Exception? failure = null;
        var restorer = new Thread(() =>
        {
            together.SignalAndWait();
            var restores = items.Select(item => (item.Id, Restore: (Action)(() => Store.Restore(item.Id))))
                .Concat(projects.Select(one => (one.Id, Restore: (Action)(() => Store.RestoreProject(one.Id)))));
            foreach (var (id, restore) in restores.Reverse())
            {
                try
                {
                    restore();
                    restored.Add(id);
                }
                catch (StoreException error) when (error.Code == "not_found")
                {
                    // cleared first
                }
                catch (Exception error)
                {
                    failure = error;
                }
            }
        });
        restorer.Start();
        together.SignalAndWait();

        Upkeep.RunIfDue();

        restorer.Join();
        Assert.Null(failure);
        foreach (var item in items)
        {
            if (restored.Contains(item.Id))
            {
                Assert.Equal("first more", Docs.Read(item.Id).Text);
                Assert.Equal(1, Count("revisions", "item_id", item.Id));
            }
            else
            {
                AssertGone(item);
            }
        }

        foreach (var one in projects)
        {
            var expected = restored.Contains(one.Id) ? 2 : 0;
            Assert.Equal(expected, Count("items", "project_id", one.Id));
        }
    }

    [Fact]
    public void Clock_set_back_removes_nothing_and_the_next_run_comes_within_24_hours()
    {
        var project = Store.CreateProject("Paper");
        var item = Text(project, "a.tex");
        Pass(TimeSpan.FromDays(200));
        Store.Delete(item.Id);
        _app.Sql(
            $"INSERT INTO sessions(hash, created_at, used_at) VALUES('later', {_app.Now()}, {_app.Now()})");
        Assert.True(Upkeep.RunIfDue());

        _app.Clock.AdjustTime(_app.Clock.GetUtcNow() - TimeSpan.FromDays(150));
        Upkeep.RunIfDue();
        Pass(TimeSpan.FromHours(24));

        Assert.True(Upkeep.RunIfDue(), "A clock set back must not stop the runs for more than 24 hours.");
        AssertKept(item);
        Assert.Equal(1, Count("sessions", "hash", "later"));
    }

    // Rule 8: sessions and keys

    [Fact]
    public void Sessions_unused_for_90_days_are_removed_and_keys_stay()
    {
        var (_, key) = _app.Services.GetRequiredService<ClaudeKeys>().Create("Ayşe");
        var old = _app.Now();
        var exactly = old + 1;
        foreach (var (hash, used, ended) in new[]
        {
            ("old", old, "NULL"), ("old-ended", old, "1"), ("exactly", exactly, "NULL"),
        })
        {
            _app.Sql(
                $"INSERT INTO sessions(hash, created_at, used_at, ended_at) VALUES('{hash}', {used}, {used}, {ended})");
        }

        Pass(TimeSpan.FromDays(90) + Millisecond);
        _app.Sql(
            "INSERT INTO sessions(hash, created_at, used_at, ended_at) "
            + $"VALUES('new-ended', {_app.Now()}, {_app.Now()}, {_app.Now()})");

        Upkeep.RunIfDue();

        Assert.Equal(0, Count("sessions", "hash", "old"));
        Assert.Equal(0, Count("sessions", "hash", "old-ended"));
        Assert.Equal(1, Count("sessions", "hash", "exactly"));
        Assert.Equal(1, Count("sessions", "hash", "new-ended"));
        Assert.Equal("Ayşe", _app.Services.GetRequiredService<ClaudeKeys>().NameFor(key));
    }

    // Rule 9: log files

    [Fact]
    public void Old_stdout_logs_are_deleted_and_nothing_else_in_App_Data()
    {
        using var site = new TempSite();
        var logs = Directory.CreateDirectory(Path.Combine(site.AppData, "logs")).FullName;
        using var app = new TestApp { BackgroundUpkeep = false, LogsDir = logs };
        app.Clock.Advance(TimeSpan.FromDays(100));
        var now = app.Clock.GetUtcNow().UtcDateTime;
        string Put(string folder, string name, TimeSpan age)
        {
            var file = Path.Combine(folder, name);
            File.WriteAllText(file, "x");
            File.SetLastWriteTimeUtc(file, now - age);
            return file;
        }

        var tooOld = Put(logs, "stdout_1.log", TimeSpan.FromDays(14) + TimeSpan.FromMinutes(1));
        string[] stay =
        [
            Put(logs, "stdout_2.log", TimeSpan.FromDays(14)),
            Put(logs, "stdout_3.log", TimeSpan.FromDays(1)),
            Put(logs, "other.log", TimeSpan.FromDays(60)),
            Put(logs, "stdout.txt", TimeSpan.FromDays(60)),
            Put(site.AppData, "stdout_4.log", TimeSpan.FromDays(60)),
            Put(site.AppData, "ltx-data.txt", TimeSpan.FromDays(60)),
        ];

        app.Services.GetRequiredService<Upkeep>().RunIfDue();

        Assert.False(File.Exists(tooOld), "A stdout log older than 14 days must be deleted.");
        Assert.All(stay, file => Assert.True(File.Exists(file), $"{Path.GetFileName(file)} must stay."));
    }

    [Fact]
    public void Log_that_cannot_be_deleted_is_skipped()
    {
        var logs = Directory.CreateTempSubdirectory("ltx-logs-").FullName;
        try
        {
            using var app = new TestApp { BackgroundUpkeep = false, LogsDir = logs };
            var file = Path.Combine(logs, "stdout_1.log");
            File.WriteAllText(file, "x");
            File.SetLastWriteTimeUtc(file, app.Clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(20));
            using var locked = new ReadOnlyFolder(logs);

            var ran = app.Services.GetRequiredService<Upkeep>().RunIfDue();

            Assert.True(ran);
            Assert.True(File.Exists(file));
        }
        finally
        {
            Directory.Delete(logs, recursive: true);
        }
    }

    // Rule 10: errors never stop the app

    [Fact]
    public async Task Failing_timer_run_does_not_stop_the_app()
    {
        using var app = new TestApp();
        var backups = Path.Combine(app.DataDir, "backups");
        File.WriteAllText(backups, "a file where the folder should be");
        var client = app.CreateClient();
        await Task.Delay(500);
        app.Clock.Advance(TimeSpan.FromMinutes(2));
        await Task.Delay(500);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health")).StatusCode);
        Assert.False(
            app.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()
                .ApplicationStopping.IsCancellationRequested,
            "An error in the upkeep must not stop the app.");
        File.Delete(backups);
        await StepUntil(
            app,
            TimeSpan.FromHours(1),
            () => Directory.Exists(backups) && Directory.GetFiles(backups, "ltx-*.db").Length > 0,
            "The timer must go on after a failed run.");
    }

    // Health

    private static async Task<string?> BackupState(TestApp app) =>
        (await (await app.CreateClient().GetAsync("/api/health")).Json()).GetProperty("backup").GetString();

    [Fact]
    public async Task Health_says_none_without_a_backup()
    {
        Assert.Equal("none", await BackupState(_app));

        PutBackup("notes.txt");
        PutBackup("ltx-0123abcd.tmp");

        Assert.Equal("none", await BackupState(_app));
    }

    [Theory]
    [InlineData(0, "ok")]
    [InlineData(3, "ok")]
    [InlineData(4, "old")]
    public async Task Health_says_old_when_the_newest_backup_is_over_3_days_old(int days, string expected)
    {
        Pass(TimeSpan.FromDays(20) + TimeSpan.FromHours(12));
        PutBackup(Name(days));
        PutBackup(Name(days + 10));

        Assert.Equal(expected, await BackupState(_app));
    }

    [Fact]
    public async Task Health_says_ok_after_a_run()
    {
        Upkeep.RunIfDue();

        Assert.Equal("ok", await BackupState(_app));
    }

    [Fact]
    public async Task Health_says_none_after_a_failed_start()
    {
        Directory.Delete(_app.DataDir);
        File.WriteAllText(_app.DataDir, "");

        Assert.Equal("none", await BackupState(_app));
    }

    // Rule 11: the README

    [Theory]
    [InlineData("ltx-data/backups")]
    [InlineData("App_Data/ltx/backups")]
    [InlineData("/status.html")]
    [InlineData("File Manager")]
    [InlineData("ltx.db-wal")]
    [InlineData("ltx.db-shm")]
    [InlineData("App_Data/ltx-data.txt")]
    public void README_says_how_to_download_and_put_back_a_backup(string expected) =>
        Assert.Contains(expected, Readme(), StringComparison.Ordinal);

    [Theory]
    [InlineData("LaTeX")]
    [InlineData("Plesk")]
    [InlineData("`main`")]
    [InlineData("tools/new-setup-code.sh")]
    [InlineData("tools/setup.sh")]
    [InlineData("dotnet build Ltx.slnx")]
    [InlineData("dotnet test Ltx.slnx")]
    [InlineData("dotnet format Ltx.slnx --verify-no-changes")]
    [InlineData("node --test \"tests/js/*.test.mjs\"")]
    [InlineData("`dev`")]
    [InlineData("](tools/tectonic/README.md)")]
    [InlineData("biber")]
    [InlineData("fonts")]
    [InlineData("The password and the Claude keys of that day are back, so change the password.")]
    [InlineData("Everybody reloads the page.")]
    public void README_says_what_LTX_is_how_it_is_set_up_and_worked_on(string expected) =>
        Assert.Contains(expected, Readme(), StringComparison.Ordinal);

    [Fact]
    public void README_no_longer_says_work_in_progress() =>
        Assert.DoesNotContain("Work in progress", Readme(), StringComparison.OrdinalIgnoreCase);

    private static string Readme()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Ltx.slnx")))
        {
            folder = folder.Parent!;
        }

        return File.ReadAllText(Path.Combine(folder.FullName, "README.md"));
    }
}
