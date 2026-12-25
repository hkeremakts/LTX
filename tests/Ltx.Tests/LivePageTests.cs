using System.Net;

namespace Ltx.Tests;

/// <summary>The page files for writing together. How they look and react is checked by hand.</summary>
public sealed class LivePageTests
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
    [InlineData("/js/name.js")]
    [InlineData("/js/sync.js")]
    [InlineData("/js/live.js")]
    [InlineData("/js/editor.js")]
    public async Task Script_is_served_and_never_inserts_text_as_HTML(string address)
    {
        var script = await Read(address);

        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("outerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
    }

    [Theory]
    [InlineData("Saved")]
    [InlineData("Saving…")]
    [InlineData("Offline – your text is kept in this tab")]
    [InlineData("Download my version")]
    [InlineData("Reload")]
    [InlineData("Restore file")]
    [InlineData("Your name")]
    public async Task Page_has_the_text(string text)
    {
        Assert.Contains(text, await Read(
            "/index.html", "/js/app.js", "/js/tree.js", "/js/name.js", "/js/editor.js"));
    }
}
