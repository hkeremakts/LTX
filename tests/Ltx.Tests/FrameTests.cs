using System.Net;
using System.Text.RegularExpressions;

namespace Ltx.Tests;

/// <summary>The files of the page. How it looks and reacts is checked by hand.</summary>
public sealed class FrameTests
{
    private static readonly string[] Scripts =
        ["/js/app.js", "/js/api.js", "/js/login.js", "/js/password.js", "/js/status.js"];

    private static async Task<string> PageAndScripts()
    {
        using var app = new TestApp();
        var client = app.Browser();
        var texts = new List<string>();
        foreach (var address in Scripts.Prepend("/index.html"))
        {
            var response = await client.GetAsync(address);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address} is missing.");
            texts.Add(await response.Content.ReadAsStringAsync());
        }

        return string.Join('\n', texts);
    }

    [Theory]
    [InlineData("/app.css", "text/css")]
    [InlineData("/js/app.js", "text/javascript")]
    [InlineData("/js/api.js", "text/javascript")]
    [InlineData("/js/login.js", "text/javascript")]
    [InlineData("/js/password.js", "text/javascript")]
    public async Task Page_file_is_served_without_a_session(string address, string type)
    {
        using var app = new TestApp();

        var response = await app.Browser().GetAsync(address);

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address} is missing.");
        Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("The setup code is missing in this release.")]
    [InlineData("Everyone else is signed out, and every Claude has to be connected again")]
    [InlineData("easy to guess")]
    [InlineData("Change password")]
    [InlineData("Status")]
    [InlineData("Sign out")]
    public async Task Page_has_the_text(string text)
    {
        Assert.Contains(text, await PageAndScripts());
    }

    [Fact]
    public async Task Page_never_inserts_text_as_HTML()
    {
        var page = await PageAndScripts();

        Assert.DoesNotContain("innerHTML", page);
        Assert.DoesNotContain("outerHTML", page);
        Assert.DoesNotContain("insertAdjacentHTML", page);
    }

    [Theory]
    [InlineData("/index.html")]
    [InlineData("/status.html")]
    public async Task Page_has_no_inline_script_because_the_policy_blocks_it(string address)
    {
        using var app = new TestApp();

        var page = await app.Browser().GetStringAsync(address);

        var scripts = Regex.Matches(page, "<script\\b[^>]*>", RegexOptions.IgnoreCase);
        Assert.NotEmpty(scripts);
        Assert.All(scripts, script => Assert.Contains(" src=", script.Value));
        Assert.DoesNotMatch("(?i)\\son[a-z]+\\s*=", page);
    }

    [Fact]
    public async Task Start_page_loads_the_style_and_the_app_as_a_module()
    {
        using var app = new TestApp();

        var page = await app.Browser().GetStringAsync("/");

        Assert.Contains("app.css", page);
        Assert.Matches("<script[^>]*type=\"module\"[^>]*js/app\\.js|<script[^>]*js/app\\.js[^>]*type=\"module\"", page);
        Assert.Contains("<dialog", await PageAndScripts());
    }

    [Theory]
    [InlineData("--paper", "#FAF8F3")]
    [InlineData("--panel", "#F1EDE4")]
    [InlineData("--line", "#DDD6C8")]
    [InlineData("--ink", "#23211D")]
    [InlineData("--soft", "#6E675B")]
    [InlineData("--accent", "#1F5C57")]
    [InlineData("--error", "#A4372B")]
    public async Task Style_defines_the_colour(string name, string value)
    {
        using var app = new TestApp();

        var response = await app.Browser().GetAsync("/app.css");

        Assert.True(response.IsSuccessStatusCode, "/app.css is missing.");
        Assert.Matches($"(?i){name}\\s*:\\s*{value}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Status_page_asks_for_the_recent_errors()
    {
        using var app = new TestApp();

        var script = await app.Browser().GetStringAsync("/js/status.js");

        Assert.Contains("api/errors", script);
    }
}
