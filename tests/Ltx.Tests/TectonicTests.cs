using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ltx.Tests;

/// <summary>Finding, installing and running the program, with a shell script in its place.</summary>
public sealed class TectonicTests : IDisposable
{
    private const string Download =
        "https://github.com/hkeremakts/LTX/releases/download/tectonic-0.17.0-ltx.1/"
        + "tectonic-0.17.0-ltx.1-x86_64-pc-windows-msvc.zip";

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    private readonly FakeTectonic _fake = new();
    private readonly TestApp _app = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("ltx-run-").FullName;

    public TectonicTests()
    {
        _app.Settings["LTX_TECTONIC"] = _fake.Program;
        Directory.CreateDirectory(Path.Combine(_folder, "src"));
        File.WriteAllText(Path.Combine(_folder, "src", "main.tex"), "text");
    }

    public void Dispose()
    {
        _app.Dispose();
        _fake.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private Tectonic Tectonic => _app.Services.GetRequiredService<Tectonic>();

    private Task<TectonicRun> Run(TimeSpan? limit = null) =>
        Tectonic.Run(_folder, "main.tex", limit ?? Long, CancellationToken.None);

    [Fact]
    public async Task Program_is_the_one_that_is_set() =>
        Assert.Equal(_fake.Program, await Tectonic.Program(CancellationToken.None));

    [Fact]
    public async Task Missing_program_says_to_run_the_setup()
    {
        _app.Settings["LTX_TECTONIC"] = Path.Combine(_folder, "nothing");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Tectonic.Program(CancellationToken.None));

        Assert.Contains("Run tools/setup.sh", error.Message);
        Assert.DoesNotContain(_folder, error.Message);
    }

    [Fact]
    public async Task In_development_the_program_of_the_setup_is_used()
    {
        _app.Settings.Remove("LTX_TECTONIC");
        _app.EnvironmentName = "Development";
        var local = Path.Combine(RepoRoot(), ".local", "tectonic", "tectonic");

        if (File.Exists(local))
        {
            Assert.Equal(local, Path.GetFullPath(await Tectonic.Program(CancellationToken.None)));
        }
        else
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => Tectonic.Program(CancellationToken.None));
            Assert.Contains("Run tools/setup.sh", error.Message);
        }
    }

    [Fact]
    public async Task Run_gives_the_exit_code_and_both_outputs()
    {
        _fake.Do("echo to-out; echo to-err >&2; exit 3");

        var run = await Run();

        Assert.Equal(3, run.ExitCode);
        Assert.Contains("to-out", run.Output);
        Assert.Contains("to-err", run.Output);
        Assert.Null(run.Stopped);
    }

    [Fact]
    public async Task Run_over_the_time_limit_is_stopped_with_all_its_processes()
    {
        var note = Path.Combine(_folder, "child");
        _fake.Do($"sleep 60 & echo $! > \"{note}\"; wait");
        var watch = Stopwatch.StartNew();

        var run = await Run(TimeSpan.FromSeconds(2));

        Assert.Equal("time", run.Stopped);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "The run was not stopped in time.");
        var child = int.Parse(File.ReadAllText(note).Trim(), null);
        for (var tries = 0; Alive(child) && tries < 100; tries++)
        {
            await Task.Delay(50);
        }

        Assert.False(Alive(child), "A process that the program started is still running.");
    }

    [Fact]
    public async Task Output_folder_over_100_MB_stops_the_run()
    {
        _fake.Do("dd if=/dev/zero of=\"$out/big\" bs=1048576 count=101 2>/dev/null; sleep 60");

        var run = await Run();

        Assert.Equal("size", run.Stopped);
    }

    [Fact]
    public async Task Program_that_takes_too_much_memory_is_stopped()
    {
        // The script becomes one process that holds 1.2 GB.
        _fake.Do("exec perl -e '$a = \"x\" x 1200000000; sleep 60'");

        var run = await Run();

        Assert.Equal("memory", run.Stopped);
    }

    [Fact]
    public async Task Only_the_first_megabyte_of_the_output_is_kept()
    {
        _fake.Do("echo first; head -c 3000000 /dev/zero | tr '\\0' a; echo last");

        var run = await Run();

        Assert.Equal(0, run.ExitCode);
        Assert.StartsWith("first", run.Output);
        Assert.True(run.Output.Length <= 1024 * 1024, $"{run.Output.Length} characters were kept.");
    }

    [Fact]
    public async Task Install_downloads_the_release_and_names_the_step_and_status_when_it_fails()
    {
        var web = new Answers(() => new HttpResponseMessage(HttpStatusCode.NotFound));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Installer(web).Install(CancellationToken.None));

        Assert.Equal(Download, Assert.Single(web.Asked));
        Assert.Contains("download", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("404", error.Message);
        Assert.DoesNotContain(_folder, error.Message);
    }

    [Fact]
    public async Task Failed_connection_names_the_step_and_the_type_of_error()
    {
        var web = new Answers(() => throw new HttpRequestException("no network"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Installer(web).Install(CancellationToken.None));

        Assert.Contains("download", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nameof(HttpRequestException), error.Message);
    }

    [Fact]
    public async Task Wrong_checksum_deletes_the_file_and_fails()
    {
        var web = new Answers(() => new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3]) });

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Installer(web).Install(CancellationToken.None));

        Assert.Contains("checksum", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_folder, error.Message);
        // Only the file that the test itself has made is left.
        Assert.Equal(
            [Path.Combine(_folder, "src", "main.tex")],
            Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories).ToList());
    }

    [Fact]
    public async Task Installed_program_is_not_downloaded_again()
    {
        var exe = Path.Combine(_folder, "tools", "tectonic-0.17.0-ltx.1", "tectonic.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "here");
        var web = new Answers(() => throw new HttpRequestException("must not be asked"));

        Assert.Equal(exe, await Installer(web).Install(CancellationToken.None));
        Assert.Empty(web.Asked);
    }

    internal static string RepoRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Ltx.slnx")))
        {
            folder = folder.Parent;
        }

        return folder!.FullName;
    }

    private Tectonic Installer(Answers web) => new(
        new AppPaths(_folder, "fixed", "dev"),
        new ConfigurationBuilder().Build(),
        _app.Services.GetRequiredService<IHostEnvironment>(),
        web);

    private static bool Alive(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private sealed class Answers(Func<HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Asked { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(answer());
        }
    }
}
