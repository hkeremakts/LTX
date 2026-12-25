using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

public sealed class StartTests
{
    private static async Task<JsonElement> Health(HttpClient client)
    {
        var response = await client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    private static string? Text(JsonElement json, string name) => json.GetProperty(name).GetString();

    /// <summary>A file where the data folder should be: the start fails until it is removed.</summary>
    private static void BlockDataFolder(TestApp app)
    {
        Directory.Delete(app.DataDir);
        File.WriteAllText(app.DataDir, "");
    }

    private static void UnblockDataFolder(TestApp app)
    {
        File.Delete(app.DataDir);
        Directory.CreateDirectory(app.DataDir);
    }

    [Fact]
    public async Task Health_of_a_good_start()
    {
        using var app = new TestApp();

        var response = await app.CreateClient().GetAsync("/api/health");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"version\":\"dev\"", body); // tools/deploy.sh searches for this text
        Assert.Contains("\"state\":\"ok\"", body);
        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal(
            ["version", "state", "step", "reason", "error", "data", "bits", "backup"],
            json.EnumerateObject().Select(property => property.Name));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("step").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("reason").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("error").ValueKind);
        Assert.Equal("fixed", Text(json, "data"));
        Assert.Equal(Environment.Is64BitProcess ? 64 : 32, json.GetProperty("bits").GetInt32());
        Assert.Equal("none", Text(json, "backup"));
    }

    [Fact]
    public void Start_creates_the_database_before_the_first_request()
    {
        using var app = new TestApp();

        var startup = app.Services.GetRequiredService<Startup>();

        Assert.Equal("ok", startup.Report.State);
        Assert.True(startup.Ready.IsCompletedSuccessfully, "Ready completes once the state is ok.");
        Assert.True(File.Exists(Path.Combine(app.DataDir, "ltx.db")), "Startup.Run creates the database.");
    }

    [Fact]
    public async Task Missing_fixed_data_folder_is_created()
    {
        using var app = new TestApp();
        Directory.Delete(app.DataDir);

        Assert.Equal("ok", Text(await Health(app.CreateClient()), "state"));
    }

    [Fact]
    public async Task Data_folder_that_is_a_file_fails_the_start_but_the_app_runs()
    {
        using var app = new TestApp();
        BlockDataFolder(app);
        var client = app.CreateClient();

        var json = await Health(client);

        Assert.Equal("failed", Text(json, "state"));
        Assert.Contains(Text(json, "step"), new[] { "folder", "database" });
        Assert.True(
            json.GetProperty("reason").ValueKind != JsonValueKind.Null
                || json.GetProperty("error").ValueKind != JsonValueKind.Null,
            "A failed start names a reason or an error.");
        Assert.False(app.Services.GetRequiredService<Startup>().Ready.IsCompleted, "Ready waits for a good start.");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/status.html")).StatusCode);
    }

    [Fact]
    public async Task Read_only_data_folder_fails_the_start_but_the_app_runs()
    {
        using var app = new TestApp();
        using var locked = new ReadOnlyFolder(app.DataDir);

        var json = await Health(app.CreateClient());

        Assert.Equal("failed", Text(json, "state"));
        Assert.Contains(Text(json, "step"), new[] { "folder", "database" });
    }

    [Fact]
    public async Task Broken_database_is_reported_without_message_path_or_value()
    {
        using var app = new TestApp();
        File.WriteAllText(Path.Combine(app.DataDir, "ltx.db"), new string('x', 4096));

        var json = await Health(app.CreateClient());
        var body = json.GetRawText();

        Assert.Equal("failed", Text(json, "state"));
        Assert.Equal("database", Text(json, "step"));
        var error = json.GetProperty("error");
        Assert.Equal(["at", "type", "code", "method"], error.EnumerateObject().Select(property => property.Name));
        Assert.Equal(app.Clock.GetUtcNow().ToUnixTimeMilliseconds(), error.GetProperty("at").GetInt64());
        Assert.Equal("SqliteException", Text(error, "type"));
        Assert.Equal(26, error.GetProperty("code").GetInt32()); // SQLITE_NOTADB
        Assert.StartsWith("Ltx.Db", Text(error, "method"));
        Assert.DoesNotContain(Path.GetFileName(app.DataDir), body);
        Assert.DoesNotContain("not a database", body);
        Assert.DoesNotContain("xxxx", body);
    }

    [Fact]
    public async Task Newer_database_is_reported_as_the_reason()
    {
        using var app = new TestApp();
        using (var newer = new SqliteConnection($"Data Source={Path.Combine(app.DataDir, "ltx.db")};Pooling=False"))
        {
            newer.Open();
            using var command = newer.CreateCommand();
            command.CommandText = "PRAGMA user_version = 1000";
            command.ExecuteNonQuery();
        }

        var json = await Health(app.CreateClient());

        Assert.Equal("failed", Text(json, "state"));
        Assert.Equal("database", Text(json, "step"));
        Assert.Equal("newer_database", Text(json, "reason"));
    }

    [Theory]
    [InlineData("GET", "/api/anything")]
    [InlineData("POST", "/api/anything")]
    [InlineData("GET", "/api/health/other")]
    public async Task Failed_start_answers_503_under_api(string method, string address)
    {
        using var app = new TestApp();
        BlockDataFolder(app);

        var response = await app.CreateClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), address));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("not_started", Text(json, "error"));
        Assert.Equal("LTX could not start. See /status.html.", Text(json, "message"));
    }

    [Fact]
    public async Task Health_tries_the_start_again_after_30_seconds()
    {
        using var app = new TestApp();
        BlockDataFolder(app);
        var client = app.CreateClient();
        Assert.Equal("failed", Text(await Health(client), "state"));
        UnblockDataFolder(app);

        app.Clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal("failed", Text(await Health(client), "state"));

        app.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("ok", Text(await Health(client), "state"));
        Assert.True(app.Services.GetRequiredService<Startup>().Ready.IsCompletedSuccessfully, "Ready completes.");
        // No longer 503: the request now reaches the session check.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/anything")).StatusCode);
    }

    [Fact]
    public async Task Ten_health_requests_leave_no_extra_files()
    {
        using var app = new TestApp();
        var client = app.CreateClient();
        await Health(client);
        var before = Directory.GetFileSystemEntries(app.DataDir).Order().ToArray();

        for (var i = 0; i < 10; i++)
        {
            await Health(client);
        }

        Assert.Equal(before, Directory.GetFileSystemEntries(app.DataDir).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebSocket_says_hello_and_closes_normally_even_after_a_failed_start(bool failed)
    {
        using var app = new TestApp();
        if (failed)
        {
            BlockDataFolder(app);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sockets = app.Server.CreateWebSocketClient();
        using var socket = await sockets.ConnectAsync(new Uri("ws://localhost/api/health/ws"), timeout.Token);
        var buffer = new byte[100];

        var hello = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.Equal(WebSocketMessageType.Text, hello.MessageType);
        Assert.Equal("hello", Encoding.UTF8.GetString(buffer, 0, hello.Count));

        var close = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
    }

    [Fact]
    public async Task WebSocket_address_without_a_WebSocket_answers_400()
    {
        using var app = new TestApp();

        var response = await app.CreateClient().GetAsync("/api/health/ws");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
