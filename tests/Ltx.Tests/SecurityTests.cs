using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Ltx.Tests;

public sealed class SecurityTests
{
    private const string Policy =
        "default-src 'self'; img-src 'self' blob: data:; style-src 'self' 'unsafe-inline'; " +
        "font-src 'self' data: blob:; worker-src 'self' blob:; object-src 'none'; base-uri 'none'; " +
        "form-action 'self'; frame-ancestors 'none'";

    private static HttpClient Plain(TestApp app) => app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("http://localhost"),
        AllowAutoRedirect = false,
    });

    private static void AssertHeaders(HttpResponseMessage response)
    {
        var address = response.RequestMessage!.RequestUri!.AbsolutePath;
        foreach (var (name, value) in new[]
        {
            ("Content-Security-Policy", Policy),
            ("X-Content-Type-Options", "nosniff"),
            ("Referrer-Policy", "same-origin"),
        })
        {
            var found = response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
            Assert.True(found == value, $"{address} ({(int)response.StatusCode}): {name} is '{found}'.");
        }
    }

    private static async Task<WebSocket> Connect(TestApp app, string address, string? origin, string? token)
    {
        var sockets = app.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request =>
        {
            if (origin is not null)
            {
                request.Headers.Origin = origin;
            }

            if (token is not null)
            {
                request.Headers.Cookie = $"{Auth.CookieName}={token}";
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await sockets.ConnectAsync(new Uri("ws://localhost" + address), timeout.Token);
    }

    private static async Task AssertRefused(TestApp app, string address, string? origin, string? token, int status)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Connect(app, address, origin, token));
        Assert.Contains($"status code: {status}", error.Message);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/api/session?x=1")]
    [InlineData("/api/health/ws")]
    public async Task Plain_HTTP_is_redirected_to_HTTPS_on_the_server(string address)
    {
        using var app = new TestApp { EnvironmentName = "Production" };

        var response = await Plain(app).GetAsync(address);

        Assert.Equal(HttpStatusCode.PermanentRedirect, response.StatusCode);
        Assert.Equal("https://localhost" + address, response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Health_is_answered_over_plain_HTTP()
    {
        using var app = new TestApp { EnvironmentName = "Production" };

        var response = await Plain(app).GetAsync("/api/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("Testing")]
    [InlineData("Development")]
    public async Task Plain_HTTP_is_not_redirected_in_development_and_tests(string environment)
    {
        using var app = new TestApp { EnvironmentName = environment };

        var response = await Plain(app).GetAsync("/api/session");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("/", 200)]
    [InlineData("/status.html", 200)]
    [InlineData("/nothing", 404)]
    [InlineData("/api/health", 200)]
    [InlineData("/api/session", 200)]
    [InlineData("/api/errors", 401)]
    public async Task Every_answer_has_the_security_headers(string address, int status)
    {
        using var app = new TestApp();

        var response = await app.Browser().GetAsync(address);

        Assert.Equal(status, (int)response.StatusCode);
        AssertHeaders(response);
    }

    [Fact]
    public async Task Refused_origin_and_failed_start_have_the_security_headers_too()
    {
        using var app = new TestApp();
        AssertHeaders(await app.CreateClient().PostAsync("/api/logout", null));

        using var broken = new TestApp();
        Directory.Delete(broken.DataDir);
        File.WriteAllText(broken.DataDir, "");
        var response = await broken.Browser().GetAsync("/api/session");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        AssertHeaders(response);
    }

    [Theory]
    [InlineData("/api/session")]
    [InlineData("/api/health")]
    [InlineData("/api/errors")]
    public async Task API_answers_are_not_stored(string address)
    {
        using var app = new TestApp();

        var response = await app.Browser().GetAsync(address);

        Assert.True(response.Headers.CacheControl?.NoStore, $"{address} needs Cache-Control: no-store.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("https://evil.example")]
    [InlineData("https://localhost.evil.example")]
    [InlineData("https://localhost:444")]
    public async Task POST_from_another_origin_answers_403(string? origin)
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        client.DefaultRequestHeaders.Remove("Origin");
        if (origin is not null)
        {
            client.DefaultRequestHeaders.Add("Origin", origin);
        }

        foreach (var address in new[] { "/api/setup", "/api/login", "/api/password", "/api/logout", "/api/nothing" })
        {
            var response = await client.PostText(address, "{}");

            await Web.AssertError(response, HttpStatusCode.Forbidden, "origin", Messages.Origin);
        }

        client.DefaultRequestHeaders.Remove("Origin");
        Assert.True(await client.IsLoggedIn(), "A refused logout changes nothing.");
    }

    [Theory]
    [InlineData("/api/errors")]
    [InlineData("/API/errors")]
    [InlineData("/api/nothing")]
    [InlineData("/api/health/other")]
    [InlineData("/ws/nothing")]
    public async Task Everything_under_api_and_ws_needs_a_session(string address)
    {
        using var app = new TestApp();
        app.LoggedInClient();

        var response = await app.Browser().GetAsync(address);

        await Web.AssertError(response, HttpStatusCode.Unauthorized, "login", Messages.Login);
    }

    [Theory]
    [InlineData("/api/nothing")]
    [InlineData("/ws/nothing")]
    public async Task Unknown_address_answers_404_with_a_session(string address)
    {
        using var app = new TestApp();

        var response = await app.LoggedInClient().GetAsync(address);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://evil.example")]
    public async Task WebSocket_from_another_origin_is_refused_with_403(string? origin)
    {
        using var app = new TestApp();
        var token = (await app.NoCookies().Setup(app.Code, app.Password)).Token();

        await AssertRefused(app, "/ws/nothing", origin, token, 403);
    }

    [Fact]
    public async Task WebSocket_without_a_session_is_refused_with_401()
    {
        using var app = new TestApp();

        await AssertRefused(app, "/ws/nothing", "http://localhost", null, 401);
    }

    [Fact]
    public async Task WebSocket_with_origin_and_session_passes_both_checks()
    {
        using var app = new TestApp();
        var token = (await app.NoCookies().Setup(app.Code, app.Password)).Token();

        await AssertRefused(app, "/ws/nothing", "http://localhost", token, 404);
    }
}
