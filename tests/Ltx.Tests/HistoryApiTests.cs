using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>The history over HTTP.</summary>
public sealed class HistoryApiTests : IDisposable
{
    private const string NotFound = "Not found. It may have been deleted.";

    private readonly TestApp _app = new();
    private readonly HttpClient _client;
    private readonly ProjectStore _store;
    private readonly LiveDocs _docs;
    private readonly string _project;
    private readonly string _file;

    public HistoryApiTests()
    {
        _client = _app.LoggedInClient();
        _store = _app.Services.GetRequiredService<ProjectStore>();
        _docs = _app.Services.GetRequiredService<LiveDocs>();
        _project = _store.CreateProject("Paper").Id;
        _file = _store.CreateText(_project, "a.tex", "abc").Id;
    }

    public void Dispose() => _app.Dispose();

    private void Claude() => _docs.Edit(_file, "Ayşe", text => new TextEdit(text.Length, 0, "!"));

    private async Task<JsonElement> Get(string address)
    {
        var response = await _client.GetAsync(address);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address} answered {(int)response.StatusCode}.");
        return await response.Json();
    }

    [Fact]
    public async Task File_without_changes_has_an_empty_history() =>
        Assert.Equal(0, (await Get($"/api/items/{_file}/history")).GetArrayLength());

    [Fact]
    public async Task History_gives_the_revisions_with_all_fields()
    {
        var now = _app.Now();
        Claude();

        var revision = Assert.Single((await Get($"/api/items/{_file}/history")).EnumerateArray());

        Assert.True(revision.GetProperty("id").GetInt64() > 0);
        Assert.Equal("Ayşe", revision.GetProperty("author").GetString());
        Assert.Equal("claude", revision.GetProperty("source").GetString());
        Assert.Equal(0, revision.GetProperty("fromVersion").GetInt64());
        Assert.Equal(1, revision.GetProperty("toVersion").GetInt64());
        Assert.Equal(now, revision.GetProperty("startedAt").GetInt64());
        Assert.Equal(now, revision.GetProperty("endedAt").GetInt64());
    }

    [Fact]
    public async Task History_gives_50_newest_first_and_the_rest_before_the_last_one()
    {
        for (var i = 0; i < 60; i++)
        {
            Claude();
        }

        var first = (await Get($"/api/items/{_file}/history")).EnumerateArray().ToList();
        var last = first[^1].GetProperty("id").GetInt64();
        var rest = (await Get($"/api/items/{_file}/history?before={last}")).EnumerateArray().ToList();

        Assert.Equal(50, first.Count);
        Assert.Equal(59, first[0].GetProperty("fromVersion").GetInt64());
        Assert.Equal(10, rest.Count);
        Assert.Equal(9, rest[0].GetProperty("fromVersion").GetInt64());
        Assert.Equal(0, rest[^1].GetProperty("fromVersion").GetInt64());
    }

    [Fact]
    public async Task Changes_gives_the_text_and_the_updates_with_changes_as_arrays()
    {
        Claude();
        Claude();

        var answer = await Get($"/api/items/{_file}/changes?from=1");

        Assert.Equal(1, answer.GetProperty("from").GetInt64());
        Assert.Equal("abc!", answer.GetProperty("text").GetString());
        Assert.Equal(2, answer.GetProperty("version").GetInt64());
        var update = Assert.Single(answer.GetProperty("updates").EnumerateArray());
        Assert.Equal("server", update.GetProperty("clientId").GetString());
        Assert.Equal("Ayşe", update.GetProperty("author").GetString());
        var changes = update.GetProperty("changes");
        Assert.Equal(JsonValueKind.Array, changes.ValueKind);
        Assert.Equal("[4,[0,\"!\"]]", changes.GetRawText().Replace(" ", ""));
    }

    [Theory]
    [InlineData("?from=-1")]
    [InlineData("?from=2")]
    [InlineData("?from=x")]
    [InlineData("?from=")]
    [InlineData("")]
    public async Task Changes_from_a_version_that_does_not_exist_is_a_bad_request(string query)
    {
        Claude();

        await Web.AssertError(
            await _client.GetAsync($"/api/items/{_file}/changes{query}"),
            HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
    }

    [Fact]
    public async Task History_before_something_that_is_no_number_is_a_bad_request() =>
        await Web.AssertError(
            await _client.GetAsync($"/api/items/{_file}/history?before=x"),
            HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);

    [Theory]
    [InlineData("history")]
    [InlineData("changes?from=0")]
    public async Task Folder_and_binary_file_are_a_bad_request(string what)
    {
        var folder = _store.CreateFolder(_project, "parts").Id;
        var binary = _store.CreateBinary(_project, "a.png", [1, 2, 3]).Id;

        foreach (var id in new[] { folder, binary })
        {
            await Web.AssertError(
                await _client.GetAsync($"/api/items/{id}/{what}"),
                HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
        }
    }

    [Theory]
    [InlineData("history")]
    [InlineData("changes?from=0")]
    public async Task Unknown_item_is_not_found(string what) =>
        await Web.AssertError(
            await _client.GetAsync($"/api/items/nothing/{what}"),
            HttpStatusCode.NotFound, "not_found", NotFound);

    [Theory]
    [InlineData("history")]
    [InlineData("changes?from=0")]
    public async Task History_needs_a_session(string what) =>
        await Web.AssertError(
            await _app.Browser().GetAsync($"/api/items/{_file}/{what}"),
            HttpStatusCode.Unauthorized, "login", Messages.Login);
}
