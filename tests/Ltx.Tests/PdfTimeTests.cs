using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>"pdfAt" of a build result: when the PDF that is there now was built.</summary>
public sealed class PdfTimeTests : IDisposable
{
    private readonly FakeTectonic _fake = new();
    private readonly TestApp _app = new();

    public PdfTimeTests() => _app.Settings["LTX_TECTONIC"] = _fake.Program;

    public void Dispose()
    {
        _app.Dispose();
        _fake.Dispose();
    }

    private static string NewProject(TestApp app) =>
        app.Services.GetRequiredService<ProjectStore>().CreateProject("Paper").Id;

    private static async Task<JsonElement> Build(HttpClient client, string project)
    {
        var response = await client.PostAsJsonAsync($"/api/projects/{project}/build", new { name = "Ayşe" });
        return await response.Json();
    }

    private static long? PdfAt(JsonElement result)
    {
        Assert.True(result.TryGetProperty("pdfAt", out var value), $"The result needs \"pdfAt\": {result}");
        return value.ValueKind == JsonValueKind.Null ? null : value.GetInt64();
    }

    [Fact]
    public async Task Good_build_has_its_own_time_as_pdfAt()
    {
        var client = _app.LoggedInClient();
        var project = NewProject(_app);
        await Build(client, project);
        _app.Clock.Advance(TimeSpan.FromMinutes(3));

        var result = await Build(client, project);

        Assert.Equal(_app.Now(), PdfAt(result));
    }

    [Fact]
    public async Task Failed_builds_keep_the_time_of_the_last_good_one_also_after_a_restart()
    {
        var client = _app.LoggedInClient();
        var project = NewProject(_app);
        await Build(client, project);
        var good = _app.Now();
        _fake.Do("exit 1");
        _app.Clock.Advance(TimeSpan.FromMinutes(3));

        Assert.Equal(good, PdfAt(await Build(client, project)));

        using var later = new TestApp(_app);
        _app.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(good, PdfAt(await Build(later.LoggedInClient(), project)));
    }

    [Fact]
    public async Task Without_a_PDF_pdfAt_is_null()
    {
        var client = _app.LoggedInClient();
        var project = NewProject(_app);
        _fake.Do("exit 1");
        await Build(client, project);

        var result = await Build(client, project);

        Assert.Null(PdfAt(result));
    }
}
