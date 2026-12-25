using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ltx;

/// <summary>StartedAt is null in results that were stored before it was there.</summary>
public sealed record BuildResult(
    bool Ok, long At, int Milliseconds, string By, IReadOnlyList<Problem> Problems, bool HasPdf, long? PdfAt = null,
    long? StartedAt = null);

/// <summary>Builds projects: one build per project, at most two on the server.</summary>
/// <remarks>
/// The other services are resolved when they are first used: the app makes this one while it starts,
/// also when its data folder cannot be used yet.
/// </remarks>
public sealed partial class Builder
{
    private const int MostOnServer = 2;
    private const int LongestWindowsPath = 259;
    private const int LongestLog = 8 * 1024 * 1024;
    private const string Silent = "The build failed without a message.";
    private const string NoMainFile = "Choose a main file first.";

    private static readonly TimeSpan FirstLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UsualLimit = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan PdfWait = TimeSpan.FromSeconds(5);

    private readonly IServiceProvider _services;
    private readonly TimeProvider _clock;
    private readonly ILogger<Builder> _log;
    private readonly CancellationToken _stopping;
    private readonly SemaphoreSlim _slots = new(MostOnServer, MostOnServer);
    private readonly Lock _gate = new();

    // The projects that are building, each with the build that waits for the running one.
    private readonly Dictionary<string, Queue> _queues = new(StringComparer.Ordinal);

    public Builder(
        IServiceProvider services, Startup startup, IHostApplicationLifetime life, TimeProvider clock,
        ILogger<Builder> log)
    {
        _services = services;
        _clock = clock;
        _log = log;
        _stopping = life.ApplicationStopping;
        _ = CleanUp(startup.Ready);
    }

    private AppPaths Paths => _services.GetRequiredService<AppPaths>();

    private ProjectStore Store => _services.GetRequiredService<ProjectStore>();

    private string Warm => Path.Combine(Paths.Tools, "warm");

    /// <summary>The first build on a server downloads packages, so it gets more time.</summary>
    public TimeSpan Limit => File.Exists(Warm) ? UsualLimit : FirstLimit;

    public static Problem StoppedProblem(string stopped) => Error(stopped switch
    {
        "time" => "The build took too long and was stopped.",
        "memory" => "The build needed too much memory and was stopped.",
        _ => "The build wrote too much and was stopped.",
    });

    public async Task<BuildResult> Build(string projectId, string by)
    {
        Store.GetProject(projectId);
        Request request;
        lock (_gate)
        {
            if (_queues.TryGetValue(projectId, out var queue))
            {
                request = queue.Next ??= new Request(by);
            }
            else
            {
                request = new Request(by);
                _queues.Add(projectId, new Queue());
                var first = request;
                _ = Task.Run(() => Work(projectId, first));
            }
        }

        return await request.Done.Task;
    }

    /// <summary>True while a build of the project runs or waits.</summary>
    public bool IsBuilding(string projectId)
    {
        lock (_gate)
        {
            return _queues.ContainsKey(projectId);
        }
    }

    public BuildResult? Last(string projectId)
    {
        using var connection = _services.GetRequiredService<Db>().Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", Key(projectId));
        return command.ExecuteScalar() is string value
            ? JsonSerializer.Deserialize<BuildResult>(value, JsonSerializerOptions.Web)
            : null;
    }

    public string? PdfFile(string projectId)
    {
        var file = PdfPath(projectId);
        return File.Exists(file) ? file : null;
    }

    private static string Key(string projectId) => $"build:{projectId}";

    private static Problem Error(string message, string? file = null) => new("error", file, null, message);

    private string PdfPath(string projectId) => Path.Combine(Paths.Pdfs, projectId + ".pdf");

    private async Task Work(string projectId, Request request)
    {
        while (true)
        {
            try
            {
                await _slots.WaitAsync(_stopping);
                try
                {
                    request.Done.SetResult(await Once(projectId, request.By));
                }
                finally
                {
                    _slots.Release();
                }
            }
            catch (Exception error)
            {
                request.Done.TrySetException(error); // for the one who asked
            }

            lock (_gate)
            {
                var queue = _queues[projectId];
                if (queue.Next is null)
                {
                    _queues.Remove(projectId);
                    return;
                }

                request = queue.Next;
                queue.Next = null;
            }
        }
    }

    private async Task<BuildResult> Once(string projectId, string by)
    {
        var watch = Stopwatch.StartNew();
        var project = Store.GetProject(projectId);
        var hub = _services.GetRequiredService<LiveHub>();
        hub.Broadcast(projectId, new { type = "build", state = "running", by });

        bool ok;
        IReadOnlyList<Problem> problems;
        var startedAt = _clock.GetUtcNow().ToUnixTimeMilliseconds(); // before the texts are read
        try
        {
            (ok, problems) = await Compile(project);
        }
        catch (TectonicException error)
        {
            _log.LogError(error, "A build could not run Tectonic.");
            (ok, problems) = (false, [Error(error.Message)]);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The browsers must hear the end of the build, unless the project itself is gone.
            Store.GetProject(projectId);
            _log.LogError(error, "A build failed.");
            (ok, problems) = (false, [Error($"The build failed on the server ({error.GetType().Name}).")]);
        }

        Store.GetProject(projectId); // deleted in the meantime: not found
        var at = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var hasPdf = PdfFile(projectId) is not null;
        long? pdfAt = ok ? at : hasPdf ? Last(projectId)?.PdfAt : null;
        var result = new BuildResult(ok, at, (int)watch.ElapsedMilliseconds, by, problems, hasPdf, pdfAt, startedAt);
        try
        {
            Remember(projectId, result);
        }
        catch (Exception error)
        {
            // The browsers must hear the end of the build all the same.
            _log.LogError(error, "The result of a build could not be stored.");
        }

        hub.Broadcast(projectId, new { type = "build", state = "done", result });
        return result;
    }

    private void Remember(string projectId, BuildResult result)
    {
        using var connection = _services.GetRequiredService<Db>().Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO settings(key, value) VALUES($key, $value) "
            + "ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", Key(projectId));
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
        command.ExecuteNonQuery();
    }

    private async Task<(bool Ok, IReadOnlyList<Problem> Problems)> Compile(Project project)
    {
        if (project.MainFileId is null)
        {
            return (false, [Error(NoMainFile)]);
        }

        var docs = _services.GetRequiredService<LiveDocs>();
        var items = new List<Item>();
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var found = new List<Problem>();
        foreach (var item in Store.Items(project.Id))
        {
            if (item.Kind == "text")
            {
                try
                {
                    texts[item.Id] = docs.Read(item.Id).Text;
                }
                catch (StoreException error) when (error.Code == "not_found")
                {
                    continue; // deleted in the meantime
                }

                found.AddRange(BuildGuard.CheckSource(item.Path, texts[item.Id]));
            }

            items.Add(item);
        }

        var main = items.FirstOrDefault(item => item.Id == project.MainFileId);
        if (main is null)
        {
            return (false, [Error(NoMainFile)]);
        }

        if (found.Count > 0)
        {
            return (false, found.Take(20).ToList());
        }

        var folder = Path.Combine(Paths.Builds, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
        try
        {
            var source = Path.Combine(folder, "src");
            if (OperatingSystem.IsWindows())
            {
                var tooLong = items.FirstOrDefault(
                    item => Path.GetFullPath(Path.Combine(source, item.Path)).Length > LongestWindowsPath);
                if (tooLong is not null)
                {
                    return (false, [Error("The path is too long for the server", tooLong.Path)]);
                }
            }

            Fill(source, items, texts);
            var run = await _services.GetRequiredService<Tectonic>().Run(folder, main.Path, Limit, _stopping);
            var (ok, problems) = Judge(project.Id, folder, main.Path, run);
            return (ok, PointAtT1(problems, items, texts));
        }
        finally
        {
            Delete(folder);
        }
    }

    private static bool IsMissingLetters(Problem problem) =>
        problem is { Level: "error", File: null }
        && problem.Message.StartsWith(TectonicOutput.MissingLetters, StringComparison.Ordinal);

    /// <summary>
    /// Letters are missing with the old encoding T1, so the entry about them names the line that loads it,
    /// if the project has one.
    /// </summary>
    private static IReadOnlyList<Problem> PointAtT1(
        IReadOnlyList<Problem> problems, List<Item> items, Dictionary<string, string> texts)
    {
        if (!problems.Any(IsMissingLetters))
        {
            return problems;
        }

        foreach (var item in items.Where(one => one.Kind == "text"))
        {
            if (LineThatLoadsT1(texts[item.Id]) is int line)
            {
                return problems
                    .Select(one => IsMissingLetters(one)
                        ? one with
                        {
                            File = item.Path,
                            Line = line,
                            Message = one.Message.Replace(
                                TectonicOutput.ChooseFont,
                                " Remove \\usepackage[T1]{fontenc}; it is not needed here.",
                                StringComparison.Ordinal),
                        }
                        : one)
                    .ToList();
            }
        }

        return problems;
    }

    private static int? LineThatLoadsT1(string text)
    {
        var source = string.Join('\n', text.Split('\n').Select(WithoutComment));
        var found = FontEncoding().Matches(source)
            .FirstOrDefault(match => match.Groups["options"].Value.Split(',').Any(one => one.Trim() == "T1"));
        return found is null ? null : 1 + source.AsSpan(0, found.Index).Count('\n');
    }

    // A % starts a comment unless an odd number of backslashes stands before it.
    private static string WithoutComment(string line)
    {
        var backslashes = 0;
        for (var at = 0; at < line.Length; at++)
        {
            if (line[at] == '%' && backslashes % 2 == 0)
            {
                return line[..at];
            }

            backslashes = line[at] == '\\' ? backslashes + 1 : 0;
        }

        return line;
    }

    [GeneratedRegex(@"\\(?:usepackage|RequirePackage)\s*\[(?<options>[^\]]*)\]\s*\{\s*fontenc\s*\}")]
    private static partial Regex FontEncoding();

    private void Fill(string source, List<Item> items, Dictionary<string, string> texts)
    {
        Directory.CreateDirectory(source);
        foreach (var item in items)
        {
            var target = Path.Combine(source, item.Path);
            Directory.CreateDirectory(item.Kind == "folder" ? target : Path.GetDirectoryName(target)!);
            if (item.Kind == "text")
            {
                File.WriteAllText(target, texts[item.Id]);
            }
            else if (item.Kind == "binary")
            {
                byte[] bytes;
                try
                {
                    bytes = Store.ReadBytes(item.Id);
                }
                catch (StoreException error) when (error.Code == "not_found")
                {
                    continue; // deleted or replaced in the meantime
                }

                File.WriteAllBytes(target, bytes);
            }
        }
    }

    /// <summary>What the run has given. Stores the PDF of a successful one.</summary>
    private (bool Ok, IReadOnlyList<Problem> Problems) Judge(
        string projectId, string folder, string mainFile, TectonicRun run)
    {
        var output = Path.Combine(folder, "out");
        var deps = Path.Combine(output, "deps.mk");

        // A second lock: the program does not open files outside. A failed run leaves no list.
        if (File.Exists(deps) ? BuildGuard.ReadsOutside(File.ReadAllText(deps), folder) : run.ExitCode == 0)
        {
            return (false, [Error(BuildGuard.Outside)]);
        }

        var stem = Path.Combine(output, Path.GetFileNameWithoutExtension(mainFile));
        var problems = TectonicOutput.Parse(run.Output, Beginning(stem + ".log")).ToList();
        if (run.Stopped is not null)
        {
            problems.Insert(0, StoppedProblem(run.Stopped));
        }

        var pdf = new FileInfo(stem + ".pdf");
        var ok = run.Stopped is null && run.ExitCode == 0 && pdf.Exists && pdf.Length > 0;
        if (ok)
        {
            Store.GetProject(projectId); // a deleted project gets no PDF
            Publish(pdf.FullName, PdfPath(projectId));
            File.WriteAllText(Warm, "");
        }
        else if (!problems.Any(one => one.Level == "error" && !IsMissingLetters(one)))
        {
            problems.Insert(0, Error(Silent));
        }

        return (ok, problems);
    }

    private static string? Beginning(string file)
    {
        if (!File.Exists(file))
        {
            return null;
        }

        using var reader = new StreamReader(file);
        var text = new char[(int)Math.Min(new FileInfo(file).Length, LongestLog)];
        return new string(text, 0, reader.ReadBlock(text));
    }

    // Windows does not replace a file that a browser is reading, so this tries for a while.
    private void Publish(string built, string target)
    {
        Directory.CreateDirectory(Paths.Pdfs);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Move(built, target, overwrite: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                && watch.Elapsed < PdfWait)
            {
                Thread.Sleep(100);
            }
        }
    }

    private void Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(error, "A build folder could not be deleted. The next start tries again.");
        }
    }

    // Deletes what an earlier process has left, only inside Builds.
    private async Task CleanUp(Task ready)
    {
        await ready.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            var builds = new DirectoryInfo(Paths.Builds);
            if (!builds.Exists)
            {
                return;
            }

            var before = _clock.GetUtcNow().UtcDateTime - LeftoverAge;
            foreach (var leftover in builds.GetDirectories().Where(one => one.LastWriteTimeUtc < before))
            {
                Delete(leftover.FullName);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(error, "Old build folders could not be deleted.");
        }
    }

    private sealed class Queue
    {
        public Request? Next { get; set; }
    }

    private sealed class Request(string by)
    {
        public string By { get; } = by;

        public TaskCompletionSource<BuildResult> Done { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
