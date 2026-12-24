using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>Short helpers for tests that talk to the app.</summary>
internal static class Web
{
    public static Task<HttpResponseMessage> Setup(this HttpClient client, string code, string password) =>
        client.PostAsJsonAsync("/api/setup", new { code, password });

    public static Task<HttpResponseMessage> Login(this HttpClient client, string password) =>
        client.PostAsJsonAsync("/api/login", new { password });

    public static Task<HttpResponseMessage> ChangePassword(this HttpClient client, string current, string next) =>
        client.PostAsJsonAsync("/api/password", new { current, next });

    public static Task<HttpResponseMessage> Logout(this HttpClient client) =>
        client.PostAsync("/api/logout", null);

    public static Task<HttpResponseMessage> PostText(this HttpClient client, string address, string body) =>
        client.PostAsync(address, new StringContent(body, Encoding.UTF8, "application/json"));

    /// <summary>A client that keeps no cookies, so that a test can send the one it wants.</summary>
    public static HttpClient NoCookies(this TestApp app)
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = false,
        });
        client.DefaultRequestHeaders.Add("Origin", "https://localhost");
        return client;
    }

    public static Task<HttpResponseMessage> SendWithCookie(
        this HttpClient client, HttpMethod method, string address, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, address);
        request.Headers.Add("Cookie", $"{Auth.CookieName}={token}");
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return client.SendAsync(request);
    }

    /// <summary>The Set-Cookie header of the session cookie, or null.</summary>
    public static string? SessionCookie(this HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.SingleOrDefault(cookie => cookie.StartsWith(Auth.CookieName + "=", StringComparison.Ordinal))
            : null;

    public static string Token(this HttpResponseMessage response)
    {
        var cookie = response.SessionCookie();
        Assert.True(cookie is not null, $"The answer {(int)response.StatusCode} must set the session cookie.");
        return cookie.Split(';')[0][(Auth.CookieName.Length + 1)..];
    }

    public static async Task<JsonElement> Json(this HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    public static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, string code, string message)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"Expected {(int)status} {code}, got {(int)response.StatusCode} {body}");
        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal(code, json.GetProperty("error").GetString());
        Assert.Equal(message, json.GetProperty("message").GetString());
    }

    public static async Task<bool> IsLoggedIn(this HttpClient client) =>
        (await (await client.GetAsync("/api/session")).Json()).GetProperty("loggedIn").GetBoolean();

    public static object? Sql(this TestApp app, string sql)
    {
        using var connection = app.Services.GetRequiredService<Db>().Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public static long Now(this TestApp app) => app.Clock.GetUtcNow().ToUnixTimeMilliseconds();
}

/// <summary>The sentences of the errors, as the task lists them.</summary>
internal static class Messages
{
    public const string WrongPassword = "Wrong password.";
    public const string WrongCode = "Wrong setup code.";
    public const string BadPassword = "A password needs 1 to 1,000 characters and no control characters.";
    public const string Closed = "LTX is already set up.";
    public const string Locked = "LTX is not set up yet.";
    public const string Unprepared = "The setup code is missing in this release.";
    public const string Login = "Please sign in.";
    public const string Origin = "This request did not come from the LTX page.";
    public const string BadRequest = "The request could not be read.";
    public const string ServerError = "Something went wrong on the server.";

    public static string Wait(int seconds) => $"Too many wrong attempts. Try again in {seconds} seconds.";
}
