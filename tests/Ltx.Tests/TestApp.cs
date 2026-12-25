using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Ltx.Tests;

/// <summary>The app with its own empty data folder and a clock that only tests move.</summary>
public sealed class TestApp : WebApplicationFactory<Program>
{
    private readonly bool _ownsData;

    public TestApp()
    {
        _ownsData = true;
        DataDir = Directory.CreateTempSubdirectory("ltx-test-").FullName;
        Clock = new FakeTimeProvider();
        Code = Secret();
        Password = Secret();
        SetupHash = Sha256(Code);
    }

    /// <summary>The same server after a restart: same data, clock, code and password.</summary>
    public TestApp(TestApp before)
    {
        DataDir = before.DataDir;
        Clock = before.Clock;
        Code = before.Code;
        Password = before.Password;
        SetupHash = before.SetupHash;
        foreach (var (key, value) in before.Settings)
        {
            Settings[key] = value;
        }

        BackgroundUpkeep = before.BackgroundUpkeep;
        LogsDir = before.LogsDir;
    }

    /// <summary>False: the app never calls Upkeep itself, so that only the test does.</summary>
    public bool BackgroundUpkeep { get; set; } = true;

    /// <summary>AppPaths.Logs of the app. Change it only before the app is used for the first time.</summary>
    public string? LogsDir { get; set; }

    public string DataDir { get; }

    public FakeTimeProvider Clock { get; }

    /// <summary>The setup code of this test, made in memory.</summary>
    public string Code { get; }

    /// <summary>The team password of this test, made in memory.</summary>
    public string Password { get; }

    /// <summary>LTX_SETUP_HASH. Change it only before the app is used for the first time.</summary>
    public string SetupHash { get; set; }

    /// <summary>Change it only before the app is used for the first time.</summary>
    public string EnvironmentName { get; set; } = "Testing";

    /// <summary>Further settings of the app. Change them only before the app is used for the first time.</summary>
    public Dictionary<string, string> Settings { get; } = [];

    /// <summary>Everything the app has logged, with the exceptions.</summary>
    public ConcurrentQueue<string> Logged { get; } = new();

    public static string Secret(int length = 24) => RandomNumberGenerator.GetString(
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", length);

    public static string Sha256(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>A browser on the LTX page: https, cookies and the Origin header, not signed in.</summary>
    public HttpClient Browser()
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
        });
        client.DefaultRequestHeaders.Add("Origin", "https://localhost");
        return client;
    }

    /// <summary>A signed-in browser. The first one does the setup, later ones sign in.</summary>
    public HttpClient LoggedInClient()
    {
        var client = Browser();
        var response = client.PostAsJsonAsync("/api/setup", new { code = Code, password = Password })
            .GetAwaiter().GetResult();
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response = client.PostAsJsonAsync("/api/login", new { password = Password }).GetAwaiter().GetResult();
        }

        Assert.True(
            response.StatusCode == HttpStatusCode.NoContent,
            $"Signing in with /api/setup or /api/login must answer 204, not {(int)response.StatusCode}.");
        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        builder.UseSetting("LTX_DATA_DIR", DataDir);
        builder.UseSetting("LTX_SETUP_HASH", SetupHash);
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<ILoggerProvider>(new Recorder(Logged));
            if (LogsDir is not null)
            {
                services.AddSingleton(new AppPaths(DataDir, "fixed", "dev") { Logs = LogsDir });
            }

            if (!BackgroundUpkeep)
            {
                RemoveUpkeepTimer(services);
            }
        });
    }

    private static void RemoveUpkeepTimer(IServiceCollection services)
    {
        var timers = services.Where(one => one.ServiceType == typeof(IHostedService)
            && (one.ImplementationType == typeof(Upkeep)
                || one.ImplementationFactory?.Method.ReturnType == typeof(Upkeep))).ToList();
        if (timers.Count != 1)
        {
            throw new InvalidOperationException("Register Upkeep in Program.cs as the task T-011 shows.");
        }

        services.Remove(timers[0]);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!_ownsData)
        {
            return;
        }

        if (Directory.Exists(DataDir))
        {
            Directory.Delete(DataDir, recursive: true);
        }
        else
        {
            File.Delete(DataDir); // a test may have put a file in its place
        }
    }

    private sealed class Recorder(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
            // Nothing to release.
        }
    }
}
