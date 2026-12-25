using System.Net;
using System.Text.RegularExpressions;

namespace Ltx.Tests;

/// <summary>The page files for building. How they look and react is checked by hand.</summary>
public sealed class BuildPageTests
{
    private static async Task<string> Read(string address)
    {
        using var app = new TestApp();
        var response = await app.Browser().GetAsync(address);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address} is missing.");
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<string> Editor() => Regex.Match(
        await Read("/index.html"), "<section id=\"editor\".*?</section>", RegexOptions.Singleline).Value;

    [Fact]
    public async Task Page_has_a_Build_button() =>
        Assert.Matches(
            "<button[^>]*\\sid=\"build\"[^>]*>\\s*Build\\s*</button>", await Read("/index.html"));

    [Fact]
    public async Task List_of_problems_is_under_the_editor()
    {
        var editor = await Editor();

        var list = editor.IndexOf("id=\"problems\"", StringComparison.Ordinal);
        Assert.True(list >= 0, "The editor column needs an element with id=\"problems\".");
        Assert.True(list > editor.IndexOf("id=\"code\"", StringComparison.Ordinal), "The list comes after the code.");
    }

    [Fact]
    public async Task PDF_opens_in_a_new_tab()
    {
        var link = Regex.Match(await Read("/index.html"), "<a[^>]*\\sid=\"open-pdf\"[^>]*>").Value;

        Assert.Contains("target=\"_blank\"", link);
    }

    [Fact]
    public async Task Script_sets_messages_as_text_and_never_as_HTML()
    {
        var script = await Read("/js/build.js");

        Assert.Contains("textContent", script);
        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("outerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
    }
}
