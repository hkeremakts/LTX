using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>Who gets into /mcp, and what a key does not open.</summary>
public sealed class McpAccessTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private ClaudeKeys Keys => _app.Services.GetRequiredService<ClaudeKeys>();

    private static HttpRequestMessage Initialize(string address = "/mcp", params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = new StringContent(
                """
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":
                {"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
                """,
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("Accept", "application/json, text/event-stream");
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return request;
    }

    private async Task<HttpStatusCode> Status(string address = "/mcp", params (string Name, string Value)[] headers) =>
        (await _app.Plain().SendAsync(Initialize(address, headers))).StatusCode;

    private static (string, string) Bearer(string key) => ("Authorization", "Bearer " + key);

    [Fact]
    public async Task The_key_opens_mcp_as_a_bearer_token() =>
        Assert.Equal(HttpStatusCode.OK, await Status("/mcp", Bearer(Keys.Create("Ayşe").Key)));

    [Fact]
    public async Task The_key_opens_mcp_in_the_header_X_LTX_Key() =>
        Assert.Equal(HttpStatusCode.OK, await Status("/mcp", ("X-LTX-Key", Keys.Create("Ayşe").Key)));

    [Fact]
    public async Task The_same_key_in_both_headers_is_accepted()
    {
        var key = Keys.Create("Ayşe").Key;

        Assert.Equal(HttpStatusCode.OK, await Status("/mcp", Bearer(key), ("X-LTX-Key", key)));
    }

    [Fact]
    public async Task Two_different_keys_are_refused()
    {
        var first = Keys.Create("Ayşe").Key;
        var second = Keys.Create("Ali").Key;

        Assert.Equal(HttpStatusCode.Unauthorized, await Status("/mcp", Bearer(first), ("X-LTX-Key", second)));
    }

    [Theory]
    [InlineData("/mcp")]
    [InlineData("/mcp/")]
    [InlineData("/MCP")]
    public async Task Without_a_key_the_answer_is_401(string address) =>
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(address));

    [Theory]
    [InlineData("Authorization", "Bearer ltx_wrong")]
    [InlineData("Authorization", "Bearer ")]
    [InlineData("Authorization", "Bearer")]
    [InlineData("X-LTX-Key", "ltx_wrong")]
    [InlineData("X-LTX-Key", "")]
    public async Task A_wrong_or_empty_key_is_401(string header, string value)
    {
        Keys.Create("Ayşe");

        Assert.Equal(HttpStatusCode.Unauthorized, await Status("/mcp", (header, value)));
    }

    [Fact]
    public async Task A_key_without_the_word_Bearer_is_401() => Assert.Equal(
        HttpStatusCode.Unauthorized, await Status("/mcp", ("Authorization", "Basic " + Keys.Create("Ayşe").Key)));

    [Theory]
    [InlineData("key")]
    [InlineData("access_token")]
    public async Task A_key_in_the_address_is_never_accepted(string name) => Assert.Equal(
        HttpStatusCode.Unauthorized, await Status($"/mcp?{name}={Keys.Create("Ayşe").Key}"));

    [Fact]
    public async Task A_GET_without_a_key_is_401() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Plain().GetAsync("/mcp")).StatusCode);

    [Fact]
    public async Task The_session_cookie_does_not_open_mcp()
    {
        var token = (await _app.NoCookies().Setup(_app.Code, _app.Password)).Token();

        Assert.Equal(HttpStatusCode.Unauthorized, await Status("/mcp", ("Cookie", $"{Auth.CookieName}={token}")));
    }

    [Theory]
    [InlineData("/api/projects")]
    [InlineData("/api/claude")]
    [InlineData("/ws")]
    public async Task A_key_does_not_open_the_rest_of_the_app(string address)
    {
        _app.LoggedInClient();
        var key = Keys.Create("Ayşe").Key;
        var client = _app.Plain();
        client.DefaultRequestHeaders.Add("Authorization", "Bearer " + key);
        client.DefaultRequestHeaders.Add("X-LTX-Key", key);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(address)).StatusCode);
    }

    [Fact]
    public async Task Any_origin_may_call_and_gets_no_CORS_headers()
    {
        var key = Keys.Create("Ayşe").Key;

        var response = await _app.Plain().SendAsync(
            Initialize("/mcp", Bearer(key), ("Origin", "https://example.org")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(
            response.Headers, header => header.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("/.well-known/oauth-protected-resource")]
    [InlineData("/.well-known/oauth-protected-resource/mcp")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task There_is_no_other_login_to_find(string address) =>
        Assert.Equal(HttpStatusCode.NotFound, (await _app.Plain().GetAsync(address)).StatusCode);

    [Fact]
    public async Task The_refusal_does_not_point_to_another_login()
    {
        var response = await _app.Plain().SendAsync(Initialize());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("resource_metadata", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task Many_wrong_keys_do_not_block_the_right_one()
    {
        var key = Keys.Create("Ayşe").Key;
        for (var i = 0; i < 60; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Status("/mcp", Bearer("ltx_wrong" + i)));
        }

        Assert.Equal(HttpStatusCode.OK, await Status("/mcp", Bearer(key)));
    }

    [Fact]
    public async Task A_revoked_key_is_401_at_the_next_call()
    {
        var (info, key) = Keys.Create("Ayşe");
        Assert.Equal(HttpStatusCode.OK, await Status("/mcp", Bearer(key)));

        Keys.Revoke(info.Id);

        Assert.Equal(HttpStatusCode.Unauthorized, await Status("/mcp", Bearer(key)));
    }

    [Fact]
    public async Task A_new_password_ends_the_key_at_the_next_call()
    {
        var browser = _app.LoggedInClient();
        var key = Keys.Create("Ayşe").Key;
        Assert.Equal(HttpStatusCode.OK, await Status("/mcp", Bearer(key)));

        await browser.ChangePassword(_app.Password, TestApp.Secret());

        Assert.Equal(HttpStatusCode.Unauthorized, await Status("/mcp", Bearer(key)));
    }

    [Fact]
    public async Task A_call_counts_as_use_of_the_key_and_the_key_is_not_logged()
    {
        var key = Keys.Create("Ayşe").Key;

        using (var client = _app.Plain())
        {
            await using var claude = await McpHelper.Connect(client, key);
            await claude.Call("list_projects");
            await claude.Call("read_file", ("project", "none"), ("path", "main.tex"));
        }

        Assert.Equal(_app.Now(), Assert.Single(Keys.List()).UsedAt);
        Assert.DoesNotContain(_app.Logged, line => line.Contains(key[4..], StringComparison.Ordinal));
    }
}
