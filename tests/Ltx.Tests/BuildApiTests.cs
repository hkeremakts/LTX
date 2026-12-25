using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>Building over HTTP and what the browsers of the project are told.</summary>
public sealed class BuildApiTests : IDisposable
{
    private const string NotFound = "Not found. It may have been deleted.";

    private readonly FakeTectonic _fake = new();
    private readonly TestApp _app = new();

    public BuildApiTests() => _app.Settings["LTX_TECTONIC"] = _fake.Program;

    public void Dispose()
    {
        _app.Dispose();
        _fake.Dispose();
    }

    private ProjectStore Store => _app.Services.GetRequiredService<ProjectStore>();

    private static Task<HttpResponseMessage> Build(HttpClient client, string project) =>
        client.PostAsJsonAsync($"/api/projects/{project}/build", new { name = "Ayşe" });

    [Fact]
    public async Task Build_answers_with_the_result()
    {
        var client = _app.LoggedInClient();
        var project = Store.CreateProject("Paper").Id;
        _fake.Do("echo 'error: main.tex:1: Missing $ inserted'; exit 1");

        var response = await Build(client, project);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Json();
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.False(result.GetProperty("hasPdf").GetBoolean());
        Assert.Equal("Ayşe", result.GetProperty("by").GetString());
        Assert.Equal(_app.Now(), result.GetProperty("at").GetInt64());
        Assert.True(result.GetProperty("milliseconds").GetInt32() >= 0);
        var problem = Assert.Single(result.GetProperty("problems").EnumerateArray());
        Assert.Equal("error", problem.GetProperty("level").GetString());
        Assert.Equal("main.tex", problem.GetProperty("file").GetString());
        Assert.Equal(1, problem.GetProperty("line").GetInt32());
        Assert.Equal("Missing $ inserted", problem.GetProperty("message").GetString());
    }

    [Fact]
    public async Task PDF_is_shown_inline()
    {
        var client = _app.LoggedInClient();
        var project = Store.CreateProject("Paper").Id;
        await Build(client, project);

        var response = await client.GetAsync($"/api/projects/{project}/pdf");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.StartsWith("%PDF", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PDF_of_a_project_never_built_or_unknown_or_deleted_is_not_found()
    {
        var client = _app.LoggedInClient();
        var project = Store.CreateProject("Paper").Id;

        await Web.AssertError(
            await client.GetAsync($"/api/projects/{project}/pdf"), HttpStatusCode.NotFound, "not_found", NotFound);
        await Web.AssertError(
            await client.GetAsync("/api/projects/nothing/pdf"), HttpStatusCode.NotFound, "not_found", NotFound);
        await Build(client, project);
        Store.DeleteProject(project);
        await Web.AssertError(
            await client.GetAsync($"/api/projects/{project}/pdf"), HttpStatusCode.NotFound, "not_found", NotFound);
    }

    [Fact]
    public async Task Build_of_an_unknown_project_is_not_found() =>
        await Web.AssertError(
            await Build(_app.LoggedInClient(), "nothing"), HttpStatusCode.NotFound, "not_found", NotFound);

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"name\":1}")]
    public async Task Build_without_a_name_is_a_bad_request(string body)
    {
        var client = _app.LoggedInClient();
        var project = Store.CreateProject("Paper").Id;

        var response = await client.PostText($"/api/projects/{project}/build", body);

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
        Assert.Empty(_fake.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("A\u0007li")]
    [InlineData("A\nli")]
    [InlineData("abcdefghijabcdefghijabcdefghijabcdefghijx")] // 41 characters
    public async Task Build_with_a_name_that_nobody_can_join_with_is_a_bad_request(string name)
    {
        var client = _app.LoggedInClient();
        var project = Store.CreateProject("Paper").Id;

        var response = await client.PostAsJsonAsync($"/api/projects/{project}/build", new { name });

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
        Assert.Empty(_fake.Calls);
    }

    [Theory]
    [InlineData("abcdefghijabcdefghijabcdefghijabcdefghij", "abcdefghijabcdefghijabcdefghijabcdefghij")]
    [InlineData("  Ali  ", "Ali")]
    public async Task Build_takes_the_name_as_joining_does(string given, string by)
    {
        var client = _app.LoggedInClient();
        var project = Store.CreateProject("Paper").Id;

        var response = await client.PostAsJsonAsync($"/api/projects/{project}/build", new { name = given });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(by, (await response.Json()).GetProperty("by").GetString());
    }

    [Fact]
    public async Task A_name_of_40_letters_of_two_units_each_is_allowed()
    {
        var client = _app.LoggedInClient();
        var project = Store.CreateProject("Paper").Id;
        var name = string.Concat(Enumerable.Repeat("😀", 40));

        var response = await client.PostAsJsonAsync($"/api/projects/{project}/build", new { name });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Without_a_session_nothing_is_built_or_shown()
    {
        var client = _app.LoggedInClient();
        var project = Store.CreateProject("Paper").Id;
        await Build(client, project);
        var stranger = _app.Browser();

        await Web.AssertError(
            await Build(stranger, project), HttpStatusCode.Unauthorized, "login", Messages.Login);
        await Web.AssertError(
            await stranger.GetAsync($"/api/projects/{project}/pdf"),
            HttpStatusCode.Unauthorized, "login", Messages.Login);
        Assert.Single(_fake.Calls);
    }

    [Fact]
    public async Task Browsers_of_the_project_are_told_when_a_build_starts_and_ends()
    {
        var client = _app.LoggedInClient();
        var token = (await _app.NoCookies().Login(_app.Password)).Token();
        var project = Store.CreateProject("Paper").Id;
        using var socket = await Join(token, project);
        using var elsewhere = await Join(token, Store.CreateProject("Other").Id);

        await Build(client, project);

        var running = await Next(socket, "build");
        Assert.Equal("running", running.GetProperty("state").GetString());
        Assert.Equal("Ayşe", running.GetProperty("by").GetString());
        var done = await Next(socket, "build");
        Assert.Equal("done", done.GetProperty("state").GetString());
        Assert.True(done.GetProperty("result").GetProperty("ok").GetBoolean());
        Assert.True(done.GetProperty("result").GetProperty("hasPdf").GetBoolean());

        await Send(elsewhere, new { type = "ping" });
        Assert.Equal("pong", (await Receive(elsewhere)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task Someone_who_joins_later_gets_the_last_result_after_the_welcome()
    {
        var client = _app.LoggedInClient();
        var token = (await _app.NoCookies().Login(_app.Password)).Token();
        var project = Store.CreateProject("Paper").Id;
        await Build(client, project);

        using var socket = await Join(token, project);
        var done = await Receive(socket);

        Assert.Equal("build", done.GetProperty("type").GetString());
        Assert.Equal("done", done.GetProperty("state").GetString());
        Assert.Equal("Ayşe", done.GetProperty("result").GetProperty("by").GetString());
    }

    [Fact]
    public async Task Browsers_hear_the_end_of_a_build_whose_result_cannot_be_stored()
    {
        var client = _app.LoggedInClient();
        var token = (await _app.NoCookies().Login(_app.Password)).Token();
        var project = Store.CreateProject("Paper").Id;
        using var socket = await Join(token, project);
        _app.Sql(
            "CREATE TRIGGER no_result BEFORE INSERT ON settings WHEN NEW.key LIKE 'build:%' "
            + "BEGIN SELECT RAISE(ABORT, 'no room'); END");

        var response = await Build(client, project);

        Assert.True(response.IsSuccessStatusCode, $"The build must still answer, not {(int)response.StatusCode}.");
        Assert.Equal("running", (await Next(socket, "build")).GetProperty("state").GetString());
        var done = await Next(socket, "build");
        Assert.Equal("done", done.GetProperty("state").GetString());
        Assert.True(done.GetProperty("result").GetProperty("ok").GetBoolean());
        Assert.Contains(_app.Logged, line => line.Contains("no room", StringComparison.Ordinal));
    }

    /// <summary>A body of exactly this many bytes, with a good name.</summary>
    private static string BodyOf(int bytes)
    {
        const string start = "{\"name\":\"Ali\",\"more\":\"";
        const string end = "\"}";
        return start + new string('a', bytes - start.Length - end.Length) + end;
    }

    [Fact]
    public async Task Build_takes_a_body_of_64_KB_and_not_one_byte_more()
    {
        var client = _app.LoggedInClient();
        var address = $"/api/projects/{Store.CreateProject("Paper").Id}/build";

        var tooLong = await client.PostText(address, BodyOf((64 * 1024) + 1));

        await Web.AssertError(tooLong, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
        Assert.Empty(_fake.Calls);
        Assert.Equal(HttpStatusCode.OK, (await client.PostText(address, BodyOf(64 * 1024))).StatusCode);
    }

    /// <summary>A socket that has said hello and read welcome, tree and the list of people.</summary>
    private async Task<WebSocket> Join(string token, string project)
    {
        var sockets = _app.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request =>
        {
            request.Headers.Origin = "http://localhost";
            request.Headers.Cookie = $"{Auth.CookieName}={token}";
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var socket = await sockets.ConnectAsync(new Uri($"ws://localhost/ws?project={project}"), timeout.Token);
        await Send(socket, new { type = "hello", name = "Ali" });
        foreach (var type in new[] { "welcome", "tree", "people" })
        {
            Assert.Equal(type, (await Receive(socket)).GetProperty("type").GetString());
        }

        return socket;
    }

    private static async Task Send(WebSocket socket, object message)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        await socket.SendAsync(data, WebSocketMessageType.Text, true, timeout.Token);
    }

    /// <summary>The next message of this type; others are skipped.</summary>
    private static async Task<JsonElement> Next(WebSocket socket, string type)
    {
        while (true)
        {
            var message = await Receive(socket);
            if (message.GetProperty("type").GetString() == type)
            {
                return message;
            }
        }
    }

    private static async Task<JsonElement> Receive(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var message = new MemoryStream();
        var piece = new byte[65536];
        try
        {
            while (true)
            {
                var part = await socket.ReceiveAsync(new ArraySegment<byte>(piece), timeout.Token);
                Assert.True(part.MessageType != WebSocketMessageType.Close, "The server closed the socket.");
                message.Write(piece, 0, part.Count);
                if (part.EndOfMessage)
                {
                    return JsonDocument.Parse(message.ToArray()).RootElement;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("No message came.");
            return default;
        }
    }
}
