using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Ltx.Tests;

/// <summary>Making, listing and disconnecting keys from the web app.</summary>
public sealed class ClaudeApiTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static async Task<JsonElement> Make(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync("/api/claude", new { name });
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"POST /api/claude gave {(int)response.StatusCode}.");
        return await response.Json();
    }

    private static async Task<List<JsonElement>> List(HttpClient client) =>
        (await (await client.GetAsync("/api/claude")).Json()).EnumerateArray().ToList();

    private static string Text(JsonElement json, string name) => json.GetProperty(name).GetString()!;

    [Fact]
    public async Task A_new_key_comes_with_address_header_and_command()
    {
        var client = _app.LoggedInClient();

        var made = await Make(client, "Ayşe");

        var key = Text(made, "key");
        Assert.StartsWith("ltx_", key);
        Assert.Equal("https://localhost/mcp", Text(made, "url"));
        Assert.Equal("Authorization", Text(made, "header"));
        Assert.Equal($"Bearer {key}", Text(made, "value"));
        Assert.Equal(
            $"claude mcp add --transport http ltx https://localhost/mcp --header \"Authorization: Bearer {key}\"",
            Text(made, "command"));
    }

    [Fact]
    public async Task The_list_shows_name_and_times_and_never_the_key()
    {
        var client = _app.LoggedInClient();
        var key = Text(await Make(client, " Ayşe "), "key");

        var response = await client.GetAsync("/api/claude");

        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(key[4..], body);
        Assert.DoesNotContain(Auth.HashToken(key), body);
        var one = Assert.Single(await List(client));
        Assert.Equal("Ayşe", Text(one, "name"));
        Assert.NotEmpty(Text(one, "id"));
        Assert.Equal(_app.Now(), one.GetProperty("createdAt").GetInt64());
        Assert.Equal(JsonValueKind.Null, one.GetProperty("usedAt").ValueKind);
    }

    [Fact]
    public async Task Disconnect_removes_the_key_and_may_be_repeated()
    {
        var client = _app.LoggedInClient();
        await Make(client, "Ayşe");
        var id = Text(Assert.Single(await List(client)), "id");

        var first = await client.PostAsync($"/api/claude/{id}/revoke", null);
        var second = await client.PostAsync($"/api/claude/{id}/revoke", null);

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Empty(await List(client));
    }

    [Theory]
    [InlineData("{\"name\":\"\"}")]
    [InlineData("{\"name\":\"   \"}")]
    [InlineData("{\"name\":\"a\\nb\"}")]
    [InlineData("{\"name\":\"12345678901234567890123456789012345678901\"}")]
    [InlineData("{\"name\":5}")]
    [InlineData("{}")]
    [InlineData("not json")]
    public async Task A_bad_request_for_a_key_is_refused(string body)
    {
        var client = _app.LoggedInClient();

        var response = await client.PostText("/api/claude", body);

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
        Assert.Empty(await List(client));
    }

    [Theory]
    [InlineData("GET", "/api/claude")]
    [InlineData("POST", "/api/claude")]
    [InlineData("POST", "/api/claude/abc/revoke")]
    public async Task The_addresses_need_a_session(string method, string address)
    {
        _app.LoggedInClient();
        var request = new HttpRequestMessage(new HttpMethod(method), address);

        var response = await _app.Browser().SendAsync(request);

        await Web.AssertError(response, HttpStatusCode.Unauthorized, "login", Messages.Login);
    }

    [Fact]
    public async Task A_key_cannot_be_made_from_another_website()
    {
        var client = _app.LoggedInClient();
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", "https://example.org");

        var response = await client.PostAsJsonAsync("/api/claude", new { name = "Ayşe" });

        await Web.AssertError(response, HttpStatusCode.Forbidden, "origin", Messages.Origin);
    }

    [Fact]
    public async Task The_key_is_not_logged()
    {
        var client = _app.LoggedInClient();

        var key = Text(await Make(client, "Ayşe"), "key");

        Assert.DoesNotContain(_app.Logged, line => line.Contains(key[4..], StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_key_is_made_from_a_body_of_64_KB_and_not_one_byte_more()
    {
        var client = _app.LoggedInClient();
        static string BodyOf(int bytes)
        {
            const string start = "{\"name\":\"Ali\",\"more\":\"";
            const string end = "\"}";
            return start + new string('a', bytes - start.Length - end.Length) + end;
        }

        var tooLong = await client.PostText("/api/claude", BodyOf((64 * 1024) + 1));

        await Web.AssertError(tooLong, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
        Assert.Empty(await List(client));
        Assert.Equal(HttpStatusCode.OK, (await client.PostText("/api/claude", BodyOf(64 * 1024))).StatusCode);
    }
}
