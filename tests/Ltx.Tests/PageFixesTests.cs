using System.Net;
using System.Text.RegularExpressions;

namespace Ltx.Tests;

/// <summary>Small fixes in the page files that no script test can see.</summary>
public sealed class PageFixesTests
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

    [Fact]
    public async Task Password_dialog_has_a_space_between_its_attributes() =>
        Assert.Matches("<dialog id=\"password-dialog\"\\s+aria-labelledby=", await Read("/index.html"));

    [Fact]
    public async Task Page_brings_its_icon_as_a_data_address()
    {
        var page = await Read("/index.html");

        var icon = Regex.Match(page, "<link[^>]*\\srel=\"icon\"[^>]*>").Value;

        Assert.True(icon.Length > 0, "index.html needs <link rel=\"icon\">.");
        Assert.Matches("\\shref=\"data:image/", icon);
    }

    [Fact]
    public async Task Page_guards_the_whole_window_against_dropped_files() =>
        Assert.Matches(
            "(?<!function )guardFileDrops\\(window\\)",
            await Read("/js/app.js", "/js/tree.js", "/js/projects.js", "/js/upload.js"));

    [Fact]
    public async Task Name_at_a_cursor_has_a_style_that_opens_to_the_left()
    {
        var css = await Read("/app.css");

        var rule = Regex.Match(css, "\\.cm-person-name\\.opens-left\\s*\\{[^}]*\\}").Value;

        Assert.True(rule.Length > 0, "app.css needs a rule .cm-person-name.opens-left.");
        Assert.Matches("\\sleft:\\s*auto", rule);
        Assert.Matches("\\sright:", rule);
        Assert.Contains("opens-left", await Read("/js/cursors.js"));
    }
}
