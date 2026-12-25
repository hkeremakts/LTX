using System.Net;

namespace Ltx.Tests;

/// <summary>The page files for projects and the tree. How they look and react is checked by hand.</summary>
public sealed class ProjectPageTests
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

    [Theory]
    [InlineData("/js/projects.js")]
    [InlineData("/js/tree.js")]
    [InlineData("/js/tree-model.js")]
    public async Task Script_is_served_and_never_inserts_text_as_HTML(string address)
    {
        var script = await Read(address);

        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("outerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
    }

    [Theory]
    [InlineData("New project")]
    [InlineData("New file")]
    [InlineData("New folder")]
    [InlineData("Deleted files")]
    [InlineData("Rename")]
    [InlineData("Move")]
    [InlineData("Set as main file")]
    [InlineData("30 days")]
    public async Task Page_has_the_text(string text)
    {
        Assert.Contains(text, await Read("/index.html", "/js/app.js", "/js/projects.js", "/js/tree.js"));
    }
}
