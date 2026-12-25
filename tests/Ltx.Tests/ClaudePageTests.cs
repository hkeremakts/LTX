using System.Net;
using System.Text.RegularExpressions;

namespace Ltx.Tests;

/// <summary>The page files of the dialog "Connect Claude". How it looks and reacts is checked by hand.</summary>
public sealed class ClaudePageTests
{
    private static async Task<string> Read(params string[] addresses)
    {
        using var app = new TestApp();
        var client = app.Browser();
        var texts = new List<string>();
        foreach (var address in addresses)
        {
            var response = await client.GetAsync(address);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address} is missing.");
            texts.Add(await response.Content.ReadAsStringAsync());
        }

        return string.Join('\n', texts);
    }

    private static async Task<string> Dialog()
    {
        var dialog = Regex.Match(
            await Read("/index.html"), "<dialog id=\"claude-dialog\".*?</dialog>", RegexOptions.Singleline).Value;
        Assert.True(dialog.Length > 0, "index.html needs <dialog id=\"claude-dialog\">.");
        return dialog;
    }

    /// <summary>What a reader of the dialog sees: no tags, one space between words.</summary>
    private static async Task<string> Words() =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(await Dialog(), "<[^>]*>", "")), "\\s+", " ");

    [Fact]
    public async Task Menu_has_the_button() => Assert.Matches(
        "<button[^>]*\\sid=\"connect-claude\"[^>]*>\\s*Connect Claude\\s*</button>",
        Regex.Match(
            await Read("/index.html"), "<details id=\"menu\".*?</details>", RegexOptions.Singleline).Value);

    [Theory]
    [InlineData("Connect Claude")]
    [InlineData("Whoever has this key can read and change all projects.")]
    [InlineData("Claude desktop app")]
    [InlineData("Claude Code")]
    [InlineData("LTX")]
    [InlineData("Connectors")]
    [InlineData("Add custom connector")]
    [InlineData("No sign-in")]
    [InlineData("Request headers")]
    [InlineData("Advanced")]
    [InlineData("Add extra header")]
    [InlineData("authorization")]
    [InlineData("required")]
    [InlineData(
        "On a Team or Enterprise plan only an Owner can add a connector, and everyone then shares its key and its "
        + "name. Claude Code works with a key of your own on every plan.")]
    public async Task Dialog_says(string text) => Assert.Contains(text, await Words());

    [Fact]
    public async Task The_desktop_app_comes_before_Claude_Code()
    {
        var words = await Words();

        var app = words.IndexOf("Claude desktop app", StringComparison.Ordinal);
        var code = words.IndexOf("Claude Code", StringComparison.Ordinal);
        Assert.True(app >= 0 && code > app, "The part for the Claude desktop app must come first.");
    }

    [Theory]
    [InlineData("Disconnect")]
    [InlineData("Copy")]
    [InlineData("api/claude")]
    [InlineData("/revoke")]
    [InlineData("currentName")]
    [InlineData("clipboard")]
    public async Task Dialog_or_script_has(string text) =>
        Assert.Contains(text, await Dialog() + await Read("/js/claude.js"));

    [Fact]
    public async Task Script_never_inserts_text_as_HTML()
    {
        var script = await Read("/js/claude.js");

        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("outerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
    }

    [Fact]
    public async Task App_uses_the_script() => Assert.Matches("from \"\\./claude\\.js\"", await Read("/js/app.js"));
}
