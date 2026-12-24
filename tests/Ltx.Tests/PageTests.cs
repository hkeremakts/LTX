using System.Net;

namespace Ltx.Tests;

public sealed class PageTests
{
    [Theory]
    [InlineData("/", "text/html")]
    [InlineData("/index.html", "text/html")]
    [InlineData("/status.html", "text/html")]
    [InlineData("/js/status.js", "text/javascript")]
    [InlineData("/lib/pdf.mjs", "text/javascript")]
    public async Task Page_file_is_served_with_its_type_and_no_cache(string address, string type)
    {
        using var app = new TestApp();

        var response = await app.CreateClient().GetAsync(address);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoCache, $"{address} needs Cache-Control: no-cache.");
    }

    [Fact]
    public async Task Start_page_links_to_the_status_page()
    {
        using var app = new TestApp();

        var page = await app.CreateClient().GetStringAsync("/");

        Assert.Contains("status.html", page);
    }

    [Fact]
    public async Task Status_page_loads_its_script()
    {
        using var app = new TestApp();

        var page = await app.CreateClient().GetStringAsync("/status.html");

        Assert.Contains("js/status.js", page);
    }

    [Fact]
    public async Task Files_come_from_wwwroot_beside_the_app()
    {
        using var app = new TestApp();
        var name = $"test-{Guid.NewGuid():N}.txt";
        var file = Path.Combine(AppContext.BaseDirectory, "wwwroot", name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "beside the app");
        try
        {
            Assert.Equal("beside the app", await app.CreateClient().GetStringAsync("/" + name));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("/nothing")]
    [InlineData("/api/nothing")]
    [InlineData("/web.config")]
    [InlineData("/releases/")]
    [InlineData("/App_Data/ltx-data.txt")]
    [InlineData("/App_Data/ltx/ltx.db")]
    [InlineData("/ltx.db")]
    [InlineData("/Ltx.dll")]
    public async Task Unknown_address_answers_404(string address)
    {
        using var app = new TestApp();
        var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health")).StatusCode);

        var response = await client.GetAsync(address);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
