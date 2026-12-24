namespace Ltx;

/// <summary>State is "ok" or "failed". Step is "folder", "database", "note" or "host".</summary>
public sealed record StartReport(string State, string? Step, string? Reason, ErrorNote? Error, string? Data);

public sealed class Startup(IServiceProvider services, IConfiguration config, TimeProvider clock)
{
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastTry;
    private volatile StartReport _report = new("failed", "folder", null, null, null);

    public StartReport Report => _report;

    /// <summary>Completes once the state is "ok".</summary>
    public Task Ready => _ready.Task;

    public void Run()
    {
        lock (_gate)
        {
            _lastTry = clock.GetTimestamp();
            var step = "folder";
            string? data = null;
            IDisposable? held = null;
            try
            {
                var site = AppPaths.SiteRoot(AppContext.BaseDirectory);
                if (site is not null)
                {
                    held = DataFolder.Lock(site, LockWait);
                }

                var paths = services.GetRequiredService<AppPaths>();
                data = paths.Place;
                DataChoice? choice = null;
                if (paths.Place == "fixed")
                {
                    if (!DataFolder.CreateWritable(paths.DataDir))
                    {
                        throw new StartException("folder_not_writable");
                    }
                }
                else if (site is not null && string.IsNullOrEmpty(config["LTX_DATA_DIR"]))
                {
                    // The container keeps AppPaths after the first success, so check again on every try.
                    choice = DataFolder.Choose(site);

                    // Db opens the folder in AppPaths, so the note must never name another one.
                    // A new process makes both from one choice again.
                    if (choice.Folder != paths.DataDir || choice.Place != paths.Place)
                    {
                        throw new StartException("folder_changed");
                    }
                }

                step = "database";
                using (var connection = services.GetRequiredService<Db>().Open())
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT count(*) FROM sqlite_master";
                    command.ExecuteScalar();
                }

                step = "note";
                if (site is not null && choice is { Remembered: false })
                {
                    DataFolder.Remember(site, choice.Place);
                }

                _report = new StartReport("ok", null, null, null, data);
                _ready.TrySetResult();
            }
            catch (Exception error)
            {
                var note = ErrorNote.From(error, clock.GetUtcNow().ToUnixTimeMilliseconds());
                _report = new StartReport("failed", step, (error as StartException)?.Reason, note, data);
                services.GetRequiredService<ILogger<Startup>>().LogError(error, "The start failed at step {Step}.", step);
            }
            finally
            {
                held?.Dispose();
            }
        }
    }

    /// <summary>Runs a failed start again if the last try is old enough and none is running.</summary>
    internal void RetryIfDue()
    {
        if (!_gate.TryEnter())
        {
            return;
        }

        try
        {
            if (_report.State == "failed" && clock.GetElapsedTime(_lastTry) >= RetryAfter)
            {
                Run();
            }
        }
        finally
        {
            _gate.Exit();
        }
    }
}
