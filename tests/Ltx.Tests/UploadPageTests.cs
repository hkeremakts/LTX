using System.Net;

namespace Ltx.Tests;

/// <summary>The page files for upload and download. How they look and react is checked by hand.</summary>
public sealed class UploadPageTests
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
    public async Task Upload_script_is_served_and_never_inserts_text_as_HTML()
    {
        var script = await Read("/js/upload.js");

        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("outerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
    }

    [Theory]
    [InlineData("Upload")]
    [InlineData("Download")]
    [InlineData("Download as ZIP")]
    [InlineData("Replace it? The old file goes to Deleted files.")]
    [InlineData("cannot be edited until it is saved as UTF-8")]
    public async Task Page_has_the_text(string text)
    {
        Assert.Contains(text, await Read("/index.html", "/js/app.js", "/js/tree.js", "/js/upload.js"));
    }
}
