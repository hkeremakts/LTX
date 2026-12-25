using System.Net;
using System.Text.RegularExpressions;

namespace Ltx.Tests;

/// <summary>The page files of the history panel. How it looks and reacts is checked by hand.</summary>
public sealed class HistoryPageTests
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

    private static async Task<string> Panel()
    {
        var panel = Regex.Match(
            await Read("/index.html"), "<section id=\"history\".*?</section>", RegexOptions.Singleline).Value;
        Assert.True(panel.Length > 0, "index.html needs <section id=\"history\">.");
        return panel;
    }

    [Theory]
    [InlineData("/js/history.js")]
    [InlineData("/js/undo.js")]
    public async Task Script_is_served_and_never_inserts_text_as_HTML(string address)
    {
        var script = await Read(address);

        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("outerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
    }

    [Fact]
    public async Task Panel_is_hidden_at_first_and_has_a_name()
    {
        var tag = Regex.Match(await Panel(), "^<section[^>]*>").Value;

        Assert.Matches("\\shidden[\\s>=]", tag);
        Assert.Contains("aria-label=\"History\"", tag);
    }

    [Theory]
    [InlineData("history-close")]
    [InlineData("history-list")]
    [InlineData("history-note")]
    [InlineData("history-view")]
    [InlineData("history-undo")]
    [InlineData("history-back")]
    public async Task Panel_has_the_element(string id) =>
        Assert.True(
            (await Panel()).Contains($"id=\"{id}\"", StringComparison.Ordinal),
            $"section#history needs an element with id=\"{id}\".");

    [Theory]
    [InlineData("history-open", "History")]
    [InlineData("history-undo", "Undo this change")]
    [InlineData("history-back", "Go back to this version")]
    public async Task Page_has_the_button(string id, string label) =>
        Assert.Matches($"<button[^>]*\\sid=\"{id}\"[^>]*>\\s*{label}\\s*</button>", await Read("/index.html"));

    [Theory]
    [InlineData("This change is no longer in the text.")]
    [InlineData("Others have this file open")]
    [InlineData("Created")]
    [InlineData("Claude")]
    [InlineData("unifiedMergeView")]
    [InlineData("undoChange")]
    [InlineData("textsOf")]
    [InlineData("replaceChange")]
    [InlineData("/history")]
    [InlineData("/changes?from=")]
    public async Task History_script_has(string text) => Assert.Contains(text, await Read("/js/history.js"));

    [Fact]
    public async Task Change_is_shown_without_buttons_to_merge() =>
        Assert.Matches("mergeControls\\s*:\\s*false", await Read("/js/history.js"));

    [Fact]
    public async Task Undo_takes_the_synced_version_of_the_open_editor() =>
        Assert.Matches("getSyncedVersion", await Read("/js/history.js", "/js/editor.js"));

    [Fact]
    public async Task Undo_and_going_back_are_marked_as_a_change_of_their_own()
    {
        var script = await Read("/js/history.js");

        Assert.Matches("import\\s*\\{[^}]*\\bownStep\\b[^}]*\\}\\s*from\\s*\"\\./sync\\.js\"", script);
        Assert.Matches("userEvent\\s*:\\s*ownStep\\b", script);
    }

    [Fact]
    public async Task App_uses_the_history_script() =>
        Assert.Matches(
            "from \"\\./history\\.js\"",
            await Read("/js/app.js", "/js/editor.js", "/js/tree.js", "/js/projects.js"));
}
