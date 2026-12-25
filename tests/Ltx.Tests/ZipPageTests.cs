using System.Net;
using System.Text.RegularExpressions;

namespace Ltx.Tests;

/// <summary>The page files for a new project from a ZIP file. What they do is tested in tests/js.</summary>
public sealed class ZipPageTests
{
    private static async Task<string> Read(string address)
    {
        using var app = new TestApp();
        var response = await app.Browser().GetAsync(address);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address} is missing.");
        return await response.Content.ReadAsStringAsync();
    }

    private static string Tag(string page, string id)
    {
        var tag = Regex.Match(page, $"<[a-z]+\\b[^>]*\\bid=\"{id}\"[^>]*>");
        Assert.True(tag.Success, $"index.html has no element with id=\"{id}\".");
        return tag.Value;
    }

    [Fact]
    public async Task List_of_projects_has_the_button_and_a_hidden_input_for_one_ZIP_file()
    {
        var page = await Read("/index.html");
        var projects = Regex.Match(page, "<main id=\"projects\".*?</main>", RegexOptions.Singleline).Value;

        Assert.Matches("<button[^>]*id=\"zip-project\"[^>]*>New project from ZIP</button>", projects);
        var input = Tag(projects, "zip-input");
        Assert.Contains("type=\"file\"", input);
        Assert.Contains("accept=\".zip\"", input);
        Assert.Contains("hidden", input);
        Assert.DoesNotContain("multiple", input);
    }

    [Fact]
    public async Task Text_for_no_projects_mentions_the_ZIP_file()
    {
        var page = await Read("/index.html");

        var text = Regex.Match(page, "<div id=\"no-projects\".*?</div>", RegexOptions.Singleline).Value;

        Assert.Contains("ZIP", text);
    }

    [Fact]
    public async Task Page_has_the_dialog_for_the_notes()
    {
        var page = await Read("/index.html");

        Assert.StartsWith("<dialog", Tag(page, "zip-dialog"));
        Assert.Contains("The project was created", page);
        Tag(page, "zip-notes");
        Assert.Matches("<button[^>]*id=\"zip-open\"[^>]*>Open project</button>", page);
    }

    [Fact]
    public async Task Script_shares_the_sending_of_upload_js_and_never_inserts_text_as_HTML()
    {
        var script = await Read("/js/zip.js");

        Assert.Contains("\"./upload.js\"", script);
        Assert.DoesNotContain("fetch(", script);
        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("outerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
    }
}
