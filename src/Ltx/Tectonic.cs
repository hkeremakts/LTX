using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Ltx;

/// <summary>What came out of one run. Stopped is "time", "size", "memory" or null.</summary>
public sealed record TectonicRun(int? ExitCode, string Output, string? Stopped);

/// <summary>A failed install or start. The message names the step and holds no server path.</summary>
public sealed class TectonicException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Finds, installs and runs the program that builds the PDF.</summary>
public sealed class Tectonic(AppPaths paths, IConfiguration config, IHostEnvironment env, IHttpClientFactory http)
{
    // The official program lets a document leave its folder; this one does not (tools/tectonic/README.md).
    private const string Release = "tectonic-0.17.0-ltx.1";
    private const string Download =
        "https://github.com/hkeremakts/LTX/releases/download/tectonic-0.17.0-ltx.1/"
        + "tectonic-0.17.0-ltx.1-x86_64-pc-windows-msvc.zip";

    private const string Checksum = "e9c70df71d6f8322af679a37d061aa7f80ad2cc30dc4b1b268dd994c70f81db0";
    private const int MostOutput = 1024 * 1024;
    private const long MostWritten = 100L * 1024 * 1024;

    // Tectonic keeps its output in memory until the end. Usual documents need up to 300 MB.
    private const long MostMemory = 1024L * 1024 * 1024;

    private static readonly TimeSpan DownloadTime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Measure = TimeSpan.FromMilliseconds(500);

    // Time for the rest of the output after the program has ended.
    private static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _installing = new(1, 1);

    public async Task<string> Program(CancellationToken stop)
    {
        if (OperatingSystem.IsWindows() && Environment.Is64BitOperatingSystem)
        {
            return await Install(stop);
        }

        var program = Local("LTX_TECTONIC", "tectonic", "tectonic");
        return program is not null && File.Exists(program)
            ? program
            : throw new TectonicException(
                "Tectonic could not be started (step start): the program is missing. Run tools/setup.sh.");
    }

    public async Task<string> Install(CancellationToken stop)
    {
        var folder = Path.Combine(paths.Tools, Release);
        var program = Path.Combine(folder, "tectonic.exe");
        await _installing.WaitAsync(stop);
        try
        {
            if (File.Exists(program))
            {
                return program;
            }

            var step = "download";
            var archive = Path.Combine(paths.Tools, $"{Release}-{RandomId()}.zip");
            var unpacked = Path.Combine(paths.Tools, $"{Release}-{RandomId()}");
            try
            {
                Directory.CreateDirectory(paths.Tools);
                await Fetch(archive, stop);

                step = "checksum";
                await using (var file = File.OpenRead(archive))
                {
                    var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, stop));
                    if (hash != Checksum)
                    {
                        throw new InvalidDataException("The downloaded file has the wrong checksum.");
                    }
                }

                step = "unpack";
                Directory.CreateDirectory(unpacked);
                using (var zip = ZipFile.OpenRead(archive))
                {
                    var entry = zip.GetEntry("tectonic.exe")
                        ?? throw new InvalidDataException("tectonic.exe is not in the downloaded file.");
                    entry.ExtractToFile(Path.Combine(unpacked, "tectonic.exe"));
                }

                if (Directory.Exists(folder))
                {
                    File.Move(Path.Combine(unpacked, "tectonic.exe"), program);
                }
                else
                {
                    Directory.Move(unpacked, folder);
                }

                return program;
            }
            catch (Exception error) when (!stop.IsCancellationRequested)
            {
                throw new TectonicException(
                    $"Tectonic could not be installed (step {step}, {Detail(error)}).", error);
            }
            finally
            {
                TryDelete(() => File.Delete(archive));
                TryDelete(() =>
                {
                    if (Directory.Exists(unpacked))
                    {
                        Directory.Delete(unpacked, recursive: true);
                    }
                });
            }
        }
        finally
        {
            _installing.Release();
        }
    }

    public async Task<TectonicRun> Run(string folder, string mainFile, TimeSpan limit, CancellationToken stop)
    {
        var program = await Program(stop);
        var output = Path.Combine(folder, "out");
        var home = Path.Combine(paths.Tools, "home");
        var roaming = Path.Combine(home, "AppData", "Roaming");
        var local = Path.Combine(home, "AppData", "Local");
        var cache = Path.Combine(paths.Tools, "cache");
        if (!OperatingSystem.IsWindows())
        {
            cache = Local("LTX_TECTONIC_CACHE", "tectonic-cache") ?? cache;
        }

        foreach (var needed in new[] { output, roaming, local, cache })
        {
            Directory.CreateDirectory(needed);
        }

        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = Path.Combine(folder, "src"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        string[] arguments =
        [
            "-X", "compile", "--untrusted", "--keep-logs", "--outdir", output,
            "--makefile-rules", Path.Combine(output, "deps.mk"),
            mainFile.StartsWith('-') ? "./" + mainFile : mainFile,
        ];
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["USERPROFILE"] = home;
        start.Environment["HOME"] = home;
        start.Environment["APPDATA"] = roaming;
        start.Environment["LOCALAPPDATA"] = local;
        start.Environment["TECTONIC_CACHE_DIR"] = cache;

        stop.ThrowIfCancellationRequested();
        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (Exception error)
        {
            throw new TectonicException($"Tectonic could not be started (step start, {Detail(error)}).", error);
        }

        using (process)
        {
            var written = new StringBuilder();
            var errors = new StringBuilder();
            string? stopped;
            Task drained;
            try
            {
                process.StandardInput.Close();
                drained = Task.WhenAll(Drain(process.StandardOutput, written), Drain(process.StandardError, errors));
                stopped = await Watch(process, output, limit, stop);
            }
            finally
            {
                Kill(process); // does nothing after a normal end
            }

            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAny(drained, Task.Delay(DrainTime, CancellationToken.None));

            // The errors come first, so that a lot of other output cannot push them out.
            var all = new StringBuilder();
            lock (errors)
            {
                all.Append(errors);
            }

            if (all.Length > 0 && all[^1] != '\n')
            {
                all.Append('\n');
            }

            lock (written)
            {
                all.Append(written);
            }

            var text = all.ToString(0, Math.Min(all.Length, MostOutput));
            return new TectonicRun(stopped is null ? process.ExitCode : null, text, stopped);
        }
    }

    /// <summary>Waits for the end of the program and stops it at a limit.</summary>
    private static async Task<string?> Watch(Process process, string output, TimeSpan limit, CancellationToken stop)
    {
        var exited = process.WaitForExitAsync(CancellationToken.None);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var left = limit - watch.Elapsed;
            var pause = left < Measure ? TimeSpan.FromTicks(Math.Max(left.Ticks, 0)) : Measure;
            await Task.WhenAny(exited, Task.Delay(pause, stop));
            stop.ThrowIfCancellationRequested();
            if (SizeOf(output) > MostWritten)
            {
                return "size";
            }

            if (MemoryOf(process) > MostMemory)
            {
                return "memory";
            }

            if (exited.IsCompleted)
            {
                return null;
            }

            if (watch.Elapsed >= limit)
            {
                return "time";
            }
        }
    }

    private static long MemoryOf(Process process)
    {
        try
        {
            process.Refresh();
            return process.HasExited ? 0 : process.WorkingSet64;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            return 0; // it has ended in the meantime
        }
    }

    private static long SizeOf(string folder)
    {
        var sum = 0L;
        try
        {
            // This overload also lists hidden and system files, which count like all others.
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    sum += file.Length;
                }
                catch (IOException)
                {
                    // Gone in the meantime.
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Changed while it was read; the next measure sees it.
        }

        return sum;
    }

    // Keeps the beginning and goes on reading, so that the program never waits for a full pipe.
    private static async Task Drain(StreamReader reader, StringBuilder kept)
    {
        var piece = new char[8192];
        try
        {
            int count;
            while ((count = await reader.ReadAsync(piece)) > 0)
            {
                lock (kept)
                {
                    kept.Append(piece, 0, Math.Min(count, MostOutput - kept.Length));
                }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // The pipe was closed.
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or AggregateException)
        {
            // It has ended already.
        }
    }

    private async Task Fetch(string target, CancellationToken stop)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(stop);
        time.CancelAfter(DownloadTime);
        using var client = http.CreateClient();
        using var response = await client.GetAsync(
            new Uri(Download), HttpCompletionOption.ResponseHeadersRead, time.Token);
        response.EnsureSuccessStatusCode();
        await using var file = File.Create(target);
        await response.Content.CopyToAsync(file, time.Token);
    }

    /// <summary>The set path, in Development the one of tools/setup.sh, otherwise null.</summary>
    private string? Local(string setting, params string[] inLocal)
    {
        var set = config[setting];
        if (!string.IsNullOrEmpty(set))
        {
            return set;
        }

        return env.IsDevelopment()
            ? Path.GetFullPath(Path.Combine([env.ContentRootPath, "..", "..", ".local", .. inLocal]))
            : null;
    }

    private static string Detail(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } =>
            string.Create(CultureInfo.InvariantCulture, $"HTTP {(int)status}"),
        Win32Exception win => string.Create(CultureInfo.InvariantCulture, $"code {win.NativeErrorCode}"),
        _ => error.GetType().Name,
    };

    private static string RandomId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    private static void TryDelete(Action delete)
    {
        try
        {
            delete();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A leftover in the tools folder does no harm.
        }
    }
}
