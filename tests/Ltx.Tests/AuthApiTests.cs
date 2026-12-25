using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ltx.Tests;

public sealed class AuthApiTests
{
    private static async Task AssertSession(HttpClient client, bool loggedIn, string password)
    {
        var response = await client.GetAsync("/api/session");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Json();
        Assert.Equal(["loggedIn", "password"], json.EnumerateObject().Select(property => property.Name));
        Assert.Equal(loggedIn, json.GetProperty("loggedIn").GetBoolean());
        Assert.Equal(password, json.GetProperty("password").GetString());
    }

    private static async Task AssertNoContent(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    private static async Task AssertWait(HttpResponseMessage response, int seconds)
    {
        await Web.AssertError(response, HttpStatusCode.TooManyRequests, "wait", Messages.Wait(seconds));
        Assert.Equal(TimeSpan.FromSeconds(seconds), response.Headers.RetryAfter?.Delta);
    }

    private static async Task FailThreeLogins(HttpClient client)
    {
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.Login(TestApp.Secret())).StatusCode);
        }
    }

    [Fact]
    public async Task Session_tells_the_state_before_and_after_the_setup()
    {
        using var app = new TestApp();
        var client = app.Browser();
        await AssertSession(client, loggedIn: false, "locked");

        await AssertNoContent(await client.Setup(app.Code, app.Password));

        await AssertSession(client, loggedIn: true, "ready");
        await AssertSession(app.Browser(), loggedIn: false, "ready");
    }

    [Fact]
    public async Task Unprepared_release_says_so_and_refuses_the_setup()
    {
        using var app = new TestApp { SetupHash = "" };
        var client = app.Browser();

        await AssertSession(client, loggedIn: false, "unprepared");
        await Web.AssertError(
            await client.Setup("", app.Password), HttpStatusCode.Forbidden, "unprepared", Messages.Unprepared);
    }

    [Fact]
    public async Task Setup_with_a_wrong_code_answers_wrong_code()
    {
        using var app = new TestApp();

        var response = await app.Browser().Setup(TestApp.Secret(), app.Password);

        await Web.AssertError(response, HttpStatusCode.Unauthorized, "wrong_code", Messages.WrongCode);
        Assert.Null(response.SessionCookie());
    }

    [Fact]
    public async Task Setup_with_a_bad_password_answers_bad_password()
    {
        using var app = new TestApp();

        var response = await app.Browser().Setup(app.Code, "");

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_password", Messages.BadPassword);
    }

    [Fact]
    public async Task Setup_during_a_wait_answers_wait_with_Retry_After()
    {
        using var app = new TestApp();
        var client = app.Browser();
        for (var i = 0; i < 3; i++)
        {
            await client.Setup(TestApp.Secret(), app.Password);
        }

        await AssertWait(await client.Setup(app.Code, app.Password), 10);
    }

    [Theory]
    [InlineData("right")]
    [InlineData("wrong code")]
    [InlineData("bad password")]
    [InlineData("broken JSON")]
    [InlineData("empty body")]
    public async Task Setup_after_the_setup_answers_closed_whatever_is_sent(string kind)
    {
        using var app = new TestApp();
        app.LoggedInClient();
        var client = app.Browser();

        var response = kind switch
        {
            "right" => await client.Setup(app.Code, app.Password),
            "wrong code" => await client.Setup(TestApp.Secret(), app.Password),
            "bad password" => await client.Setup(app.Code, ""),
            "broken JSON" => await client.PostText("/api/setup", "{"),
            _ => await client.PostAsync("/api/setup", null),
        };

        await Web.AssertError(response, HttpStatusCode.NotFound, "closed", Messages.Closed);
    }

    [Theory]
    [InlineData("/api/setup")]
    [InlineData("/api/login")]
    public async Task Broken_JSON_answers_bad_request(string address)
    {
        using var app = new TestApp();

        var response = await app.Browser().PostText(address, "{");

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
    }

    [Fact]
    public async Task Broken_JSON_of_a_password_change_answers_bad_request()
    {
        using var app = new TestApp();

        var response = await app.LoggedInClient().PostText("/api/password", "{");

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
    }

    [Fact]
    public async Task Login_with_the_right_password_answers_204_with_a_session()
    {
        using var app = new TestApp();
        app.LoggedInClient();
        var client = app.Browser();

        await AssertNoContent(await client.Login(app.Password));

        await AssertSession(client, loggedIn: true, "ready");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(24)]
    [InlineData(1001)]
    public async Task Login_with_a_wrong_password_answers_wrong_password(int length)
    {
        using var app = new TestApp();
        app.LoggedInClient();

        var response = await app.Browser().Login(TestApp.Secret(length));

        await Web.AssertError(response, HttpStatusCode.Unauthorized, "wrong_password", Messages.WrongPassword);
        Assert.Null(response.SessionCookie());
    }

    [Fact]
    public async Task Login_before_the_setup_answers_locked()
    {
        using var app = new TestApp();

        var response = await app.Browser().Login(app.Password);

        await Web.AssertError(response, HttpStatusCode.Forbidden, "locked", Messages.Locked);
    }

    [Fact]
    public async Task Login_during_a_wait_answers_wait_and_signed_in_browsers_go_on()
    {
        using var app = new TestApp();
        var signedIn = app.LoggedInClient();
        var client = app.Browser();
        await FailThreeLogins(client);

        await AssertWait(await client.Login(app.Password), 10);

        Assert.Equal(HttpStatusCode.OK, (await signedIn.GetAsync("/api/errors")).StatusCode);
        app.Clock.Advance(TimeSpan.FromSeconds(10));
        await AssertNoContent(await client.Login(app.Password));
    }

    [Fact]
    public async Task Ten_parallel_wrong_logins_check_at_most_three()
    {
        using var app = new TestApp();
        app.LoggedInClient();
        var client = app.Browser();

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 10).Select(_ => Task.Run(() => client.Login(TestApp.Secret()))));

        var statuses = responses.Select(response => response.StatusCode).ToList();
        var checkedCount = statuses.Count(status => status == HttpStatusCode.Unauthorized);
        Assert.InRange(checkedCount, 1, 3);
        Assert.Equal(10 - checkedCount, statuses.Count(status => status == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task Two_setups_at_once_give_one_password()
    {
        using var app = new TestApp();
        var clients = new[] { app.Browser(), app.Browser() };
        var passwords = new[] { TestApp.Secret(), TestApp.Secret() };

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 2).Select(i => Task.Run(() => clients[i].Setup(app.Code, passwords[i]))));

        var winner = Array.FindIndex(responses, response => response.StatusCode == HttpStatusCode.NoContent);
        Assert.True(winner >= 0, "One of the two setups must answer 204.");
        await Web.AssertError(responses[1 - winner], HttpStatusCode.NotFound, "closed", Messages.Closed);
        await AssertNoContent(await app.Browser().Login(passwords[winner]));
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Browser().Login(passwords[1 - winner])).StatusCode);
    }

    [Fact]
    public async Task Password_change_gives_a_new_cookie_and_signs_out_the_others()
    {
        using var app = new TestApp();
        var mine = app.LoggedInClient();
        var other = app.LoggedInClient();
        var next = TestApp.Secret();

        var response = await mine.ChangePassword(app.Password, next);

        await AssertNoContent(response);
        Assert.NotNull(response.SessionCookie());
        Assert.True(await mine.IsLoggedIn(), "This browser stays signed in.");
        Assert.False(await other.IsLoggedIn(), "The other browser is signed out.");
        await Web.AssertError(
            await other.GetAsync("/api/errors"), HttpStatusCode.Unauthorized, "login", Messages.Login);
        await AssertNoContent(await app.Browser().Login(next));
    }

    [Fact]
    public async Task Changing_to_the_same_password_works_and_signs_out_the_others()
    {
        using var app = new TestApp();
        var mine = app.LoggedInClient();
        var other = app.LoggedInClient();

        await AssertNoContent(await mine.ChangePassword(app.Password, app.Password));

        Assert.True(await mine.IsLoggedIn(), "This browser stays signed in.");
        Assert.False(await other.IsLoggedIn(), "The other browser is signed out.");
    }

    [Fact]
    public async Task Password_change_with_a_wrong_current_password_answers_403()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();

        var response = await client.ChangePassword(TestApp.Secret(), TestApp.Secret());

        await Web.AssertError(response, HttpStatusCode.Forbidden, "wrong_password", Messages.WrongPassword);
        Assert.True(await client.IsLoggedIn(), "The session stays.");
    }

    [Fact]
    public async Task Password_change_to_a_bad_password_answers_bad_password()
    {
        using var app = new TestApp();

        var response = await app.LoggedInClient().ChangePassword(app.Password, "");

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_password", Messages.BadPassword);
    }

    [Fact]
    public async Task Password_change_during_a_wait_answers_wait()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        for (var i = 0; i < 3; i++)
        {
            await client.ChangePassword(TestApp.Secret(), TestApp.Secret());
        }

        await AssertWait(await client.ChangePassword(app.Password, TestApp.Secret()), 10);
    }

    [Fact]
    public async Task Two_password_changes_at_once_let_only_one_through()
    {
        using var app = new TestApp();
        var clients = new[] { app.LoggedInClient(), app.LoggedInClient() };
        var next = new[] { TestApp.Secret(), TestApp.Secret() };

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 2).Select(i => Task.Run(() => clients[i].ChangePassword(app.Password, next[i]))));

        var winner = Array.FindIndex(responses, response => response.StatusCode == HttpStatusCode.NoContent);
        Assert.True(winner >= 0, "One of the two changes must answer 204.");
        var loser = responses[1 - winner];
        Assert.Contains(loser.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized });
        var code = (await loser.Json()).GetProperty("error").GetString();
        Assert.Contains(code, new[] { "wrong_password", "login" });
        Assert.True(await clients[winner].IsLoggedIn(), "The winner stays signed in.");
        Assert.False(await clients[1 - winner].IsLoggedIn(), "The other browser is signed out.");
        await AssertNoContent(await app.Browser().Login(next[winner]));
    }

    [Fact]
    public async Task Logout_twice_answers_204_both_times()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();

        await AssertNoContent(await client.Logout());
        await AssertNoContent(await client.Logout());

        Assert.False(await client.IsLoggedIn(), "Signed out.");
    }

    [Fact]
    public async Task Signed_out_token_does_not_work_any_more()
    {
        using var app = new TestApp();
        app.LoggedInClient();
        var client = app.NoCookies();
        var token = (await client.Login(app.Password)).Token();

        await client.SendWithCookie(HttpMethod.Post, "/api/logout", token);

        var response = await client.SendWithCookie(HttpMethod.Get, "/api/errors", token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Browser_signed_out_by_a_new_password_can_sign_in_while_its_address_waits()
    {
        using var app = new TestApp();
        var mine = app.LoggedInClient();
        var client = app.NoCookies();
        var old = (await client.Login(app.Password)).Token();
        var next = TestApp.Secret();
        await AssertNoContent(await mine.ChangePassword(app.Password, next));
        await FailThreeLogins(client);
        await AssertWait(await client.Login(next), 10);

        var response = await client.SendWithCookie(HttpMethod.Post, "/api/login", old, new { password = next });

        await AssertNoContent(response);
    }

    [Theory]
    [InlineData("Testing", true)]
    [InlineData("Development", false)]
    public async Task Session_cookie_is_protected_and_lasts_90_days(string environment, bool secure)
    {
        using var app = new TestApp { EnvironmentName = environment };

        var response = await app.NoCookies().Setup(app.Code, app.Password);

        var cookie = response.SessionCookie();
        Assert.NotNull(cookie);
        var parts = cookie.ToLowerInvariant().Split(';', StringSplitOptions.TrimEntries);
        Assert.Contains("httponly", parts);
        Assert.Contains("samesite=strict", parts);
        Assert.Contains("path=/", parts);
        Assert.Contains("max-age=7776000", parts);
        Assert.Equal(secure, parts.Contains("secure"));
        Assert.Equal(
            Auth.HashToken(response.Token()), app.Sql("SELECT hash FROM sessions"));
    }

    [Fact]
    public async Task Cookie_is_sent_again_with_90_days_once_a_day()
    {
        using var app = new TestApp();
        var client = app.NoCookies();
        var token = (await client.Setup(app.Code, app.Password)).Token();

        app.Clock.Advance(TimeSpan.FromHours(23));
        var early = await client.SendWithCookie(HttpMethod.Get, "/api/errors", token);
        Assert.Null(early.SessionCookie());

        app.Clock.Advance(TimeSpan.FromHours(2));
        var later = await client.SendWithCookie(HttpMethod.Get, "/api/errors", token);
        Assert.Equal(token, later.Token());
        Assert.Contains("max-age=7776000", later.SessionCookie()!.ToLowerInvariant());
    }

    [Fact]
    public async Task Altered_cookie_answers_401()
    {
        using var app = new TestApp();
        var client = app.NoCookies();
        var token = (await client.Setup(app.Code, app.Password)).Token();
        var altered = (token[0] == 'A' ? "B" : "A") + token[1..];

        var response = await client.SendWithCookie(HttpMethod.Get, "/api/errors", altered);

        await Web.AssertError(response, HttpStatusCode.Unauthorized, "login", Messages.Login);
    }

    [Fact]
    public async Task Errors_lists_the_recent_errors_for_a_signed_in_browser()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        app.Services.GetRequiredService<ILogger<AuthApiTests>>().LogError(new TimeoutException("hidden"), "test");

        var response = await client.GetAsync("/api/errors");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Json();
        Assert.Equal(JsonValueKind.Array, json.ValueKind);
        var note = json.EnumerateArray().First();
        Assert.Equal(["at", "type", "code", "method"], note.EnumerateObject().Select(property => property.Name));
        Assert.Equal("TimeoutException", note.GetProperty("type").GetString());
        Assert.DoesNotContain("hidden", json.GetRawText());
    }

    [Fact]
    public async Task Unhandled_error_answers_server_error_without_details_and_is_noted()
    {
        using var app = new TestApp();
        app.LoggedInClient();
        app.Sql("DROP TABLE attempts");

        var response = await app.Browser().Login(app.Password);

        await Web.AssertError(response, HttpStatusCode.InternalServerError, "server_error", Messages.ServerError);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("attempts", body);
        Assert.DoesNotContain("Sqlite", body);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.True(response.Headers.CacheControl?.NoStore, "API answers need Cache-Control: no-store.");
        var notes = app.Services.GetRequiredService<RecentErrors>().List();
        Assert.Contains(notes, note => note.Type == "SqliteException");
    }

    [Fact]
    public async Task Password_code_and_token_are_never_logged_or_sent_back()
    {
        using var app = new TestApp();
        var client = app.NoCookies();
        var wrong = TestApp.Secret();
        var next = TestApp.Secret();
        var responses = new List<HttpResponseMessage>
        {
            await client.Setup(wrong, app.Password),
            await client.Setup(app.Code, app.Password),
        };
        var token = responses[1].Token();
        responses.Add(await client.Login(wrong));
        responses.Add(await client.SendWithCookie(
            HttpMethod.Post, "/api/password", token, new { current = app.Password, next }));
        app.Sql("DROP TABLE attempts");
        responses.Add(await client.Login(next));

        var sent = string.Concat(await Task.WhenAll(responses.Select(r => r.Content.ReadAsStringAsync())));
        var logged = string.Join('\n', app.Logged);

        foreach (var secret in new[] { app.Password, app.Code, wrong, next, token })
        {
            Assert.DoesNotContain(secret, sent);
            Assert.DoesNotContain(secret, logged);
        }
    }

    [Fact]
    public async Task Body_over_64_KB_is_not_parsed_at_setup_login_and_password_change()
    {
        using var app = new TestApp();
        var client = app.Browser();
        var pad = new string('a', 70_000);

        await Web.AssertError(
            await client.PostAsJsonAsync("/api/setup", new { code = app.Code, password = app.Password, pad }),
            HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
        var signedIn = app.LoggedInClient();
        await Web.AssertError(
            await client.PostAsJsonAsync("/api/login", new { password = app.Password, pad }),
            HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
        await Web.AssertError(
            await signedIn.PostAsJsonAsync(
                "/api/password", new { current = app.Password, next = TestApp.Secret(), pad }),
            HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
    }

    [Fact]
    public async Task Body_without_a_length_is_counted_while_it_is_read()
    {
        using var app = new TestApp();
        app.LoggedInClient().Dispose();
        var body = JsonSerializer.Serialize(new { password = app.Password, pad = new string('a', 70_000) });
        using var content = new StreamContent(new OneWay(Encoding.UTF8.GetBytes(body)));
        content.Headers.ContentType = new("application/json");

        var response = await app.Browser().PostAsync("/api/login", content);

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
    }

    /// <summary>A stream that cannot tell its length, so the request has none.</summary>
    private sealed class OneWay(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public void Endpoints_of_the_API_use_only_GET_and_POST()
    {
        using var app = new TestApp();

        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => $"{method} /{endpoint.RoutePattern.RawText!.Trim('/')}"))
            .ToList();

        Assert.All(endpoints, endpoint => Assert.Matches("^(GET|POST) ", endpoint));
        string[] expected =
        [
            "GET /api/session", "POST /api/setup", "POST /api/login",
            "POST /api/password", "POST /api/logout", "GET /api/errors",
        ];
        Assert.All(expected, endpoint => Assert.Contains(endpoint, endpoints));
    }
}
