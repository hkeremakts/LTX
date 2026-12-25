using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>Projects and items over HTTP.</summary>
public sealed class ProjectApiTests
{
    private const string Taken = "This name is already used.";
    private const string NotFound = "Not found. It may have been deleted.";
    private const string Unknown = "0000000000000000";

    private static async Task<JsonElement> Get(HttpClient client, string address)
    {
        var response = await client.GetAsync(address);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {address} gave {(int)response.StatusCode}.");
        return await response.Json();
    }

    private static async Task<JsonElement> Post(HttpClient client, string address, object body)
    {
        var response = await client.PostAsJsonAsync(address, body);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"POST {address} gave {(int)response.StatusCode}.");
        return await response.Json();
    }

    private static async Task Done(HttpClient client, string address, object? body = null)
    {
        var response = body is null
            ? await client.PostAsync(address, null)
            : await client.PostAsJsonAsync(address, body);
        Assert.True(response.StatusCode == HttpStatusCode.NoContent, $"POST {address} gave {(int)response.StatusCode}.");
    }

    private static string Text(JsonElement element, string name) => element.GetProperty(name).GetString()!;

    private static async Task<string> NewProject(HttpClient client, string name = "Paper") =>
        Text(await Post(client, "/api/projects", new { name }), "id");

    [Fact]
    public async Task Projects_can_be_created_listed_and_renamed()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        Assert.Equal(0, (await Get(client, "/api/projects")).GetArrayLength());

        var created = await Post(client, "/api/projects", new { name = "Paper" });
        var id = Text(created, "id");
        await Done(client, $"/api/projects/{id}/rename", new { name = "Thesis" });

        Assert.Equal("Paper", Text(created, "name"));
        Assert.NotNull(created.GetProperty("mainFileId").GetString());
        var listed = Assert.Single((await Get(client, "/api/projects")).EnumerateArray().ToList());
        Assert.Equal(id, Text(listed, "id"));
        Assert.Equal("Thesis", Text(listed, "name"));
    }

    [Fact]
    public async Task Projects_can_be_deleted_and_restored()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        var id = await NewProject(client);

        await Done(client, $"/api/projects/{id}/delete");

        Assert.Equal(0, (await Get(client, "/api/projects")).GetArrayLength());
        var deleted = Assert.Single((await Get(client, "/api/projects/deleted")).EnumerateArray().ToList());
        Assert.Equal(id, Text(deleted, "id"));
        Assert.Equal("Paper", Text(deleted, "name"));
        Assert.Equal(app.Now(), deleted.GetProperty("deletedAt").GetInt64());

        await Done(client, $"/api/projects/{id}/restore");

        Assert.Equal(1, (await Get(client, "/api/projects")).GetArrayLength());
    }

    [Fact]
    public async Task Items_of_a_project_come_with_the_project()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        var id = await NewProject(client);

        var answer = await Get(client, $"/api/projects/{id}/items");

        Assert.Equal(id, Text(answer.GetProperty("project"), "id"));
        var items = answer.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.All(items, item =>
        {
            Assert.Equal(id, Text(item, "projectId"));
            Assert.Equal("text", Text(item, "kind"));
            Assert.True(item.GetProperty("size").GetInt64() > 0);
        });
    }

    [Fact]
    public async Task Files_and_folders_can_be_created_moved_and_read()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        var id = await NewProject(client);

        var folder = await Post(client, $"/api/projects/{id}/items", new { path = "d", kind = "folder" });
        var file = await Post(client, $"/api/projects/{id}/items", new { path = "d/a.tex", kind = "text" });
        var moved = await Post(client, $"/api/items/{Text(file, "id")}/move", new { path = "b.tex" });

        Assert.Equal("folder", Text(folder, "kind"));
        Assert.Equal("d/a.tex", Text(file, "path"));
        Assert.Equal("b.tex", Text(moved, "path"));
        Assert.Equal("", Text(await Get(client, $"/api/items/{Text(file, "id")}/text"), "text"));
    }

    [Fact]
    public async Task Items_can_be_deleted_listed_and_restored()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        var id = await NewProject(client);
        var file = await Post(client, $"/api/projects/{id}/items", new { path = "a.txt", kind = "text" });
        var item = Text(file, "id");

        await Done(client, $"/api/items/{item}/delete");

        var deleted = Assert.Single((await Get(client, $"/api/projects/{id}/deleted")).EnumerateArray().ToList());
        Assert.Equal(item, Text(deleted, "id"));
        Assert.Equal("a.txt", Text(deleted, "path"));
        Assert.Equal("text", Text(deleted, "kind"));
        Assert.Equal(app.Now(), deleted.GetProperty("deletedAt").GetInt64());

        var response = await client.PostAsync($"/api/items/{item}/restore", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("a.txt", Text(await response.Json(), "path"));
    }

    [Fact]
    public async Task Main_file_can_be_set_and_is_null_when_deleted()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        var id = await NewProject(client);
        var item = Text(await Post(client, $"/api/projects/{id}/items", new { path = "b.tex", kind = "text" }), "id");

        await Done(client, $"/api/projects/{id}/main", new { itemId = item });
        var set = (await Get(client, $"/api/projects/{id}/items")).GetProperty("project");
        Assert.Equal(item, Text(set, "mainFileId"));

        await Done(client, $"/api/items/{item}/delete");
        var after = (await Get(client, $"/api/projects/{id}/items")).GetProperty("project");
        Assert.Equal(JsonValueKind.Null, after.GetProperty("mainFileId").ValueKind);
    }

    [Theory]
    [InlineData("", "A name cannot be empty.")]
    [InlineData("../x", "A name cannot be . or ..")]
    [InlineData("C:\\x", "A name cannot contain < > : \" \\ | ? *")]
    [InlineData("con.tex", "Windows reserves this name.")]
    public async Task Bad_name_is_400(string path, string message)
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        var id = await NewProject(client);

        var response = await client.PostAsJsonAsync($"/api/projects/{id}/items", new { path, kind = "text" });

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_name", message);
    }

    [Fact]
    public async Task Empty_project_name_is_400()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();

        var response = await client.PostAsJsonAsync("/api/projects", new { name = "" });

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_name", "A name cannot be empty.");
    }

    [Fact]
    public async Task Taken_name_is_409()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        var id = await NewProject(client);

        var project = await client.PostAsJsonAsync("/api/projects", new { name = "paper" });
        var item = await client.PostAsJsonAsync($"/api/projects/{id}/items", new { path = "MAIN.tex", kind = "text" });

        await Web.AssertError(project, HttpStatusCode.Conflict, "taken", Taken);
        await Web.AssertError(item, HttpStatusCode.Conflict, "taken", Taken);
    }

    [Theory]
    [InlineData($"/api/projects/{Unknown}/items")]
    [InlineData($"/api/projects/{Unknown}/deleted")]
    [InlineData($"/api/items/{Unknown}/text")]
    public async Task Reading_an_unknown_id_is_404(string address)
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();

        var response = await client.GetAsync(address);

        await Web.AssertError(response, HttpStatusCode.NotFound, "not_found", NotFound);
    }

    [Theory]
    [InlineData($"/api/projects/{Unknown}/rename", """{"name":"x"}""")]
    [InlineData($"/api/projects/{Unknown}/delete", "")]
    [InlineData($"/api/projects/{Unknown}/restore", "")]
    [InlineData($"/api/projects/{Unknown}/main", """{"itemId":"0000000000000000"}""")]
    [InlineData($"/api/projects/{Unknown}/items", """{"path":"a","kind":"text"}""")]
    [InlineData($"/api/items/{Unknown}/move", """{"path":"a"}""")]
    [InlineData($"/api/items/{Unknown}/delete", "")]
    [InlineData($"/api/items/{Unknown}/restore", "")]
    public async Task Changing_an_unknown_id_is_404(string address, string body)
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();

        var response = await client.PostText(address, body);

        await Web.AssertError(response, HttpStatusCode.NotFound, "not_found", NotFound);
    }

    [Fact]
    public async Task Too_many_items_is_400_too_large()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        var id = await NewProject(client);
        var store = app.Services.GetRequiredService<ProjectStore>();
        for (var i = 2; i < 2000; i++)
        {
            store.CreateText(id, $"f{i}.txt", "");
        }

        var response = await client.PostAsJsonAsync($"/api/projects/{id}/items", new { path = "x", kind = "folder" });

        await Web.AssertError(response, HttpStatusCode.BadRequest, "too_large",
            "A project can hold at most 2,000 files and folders.");
    }

    [Theory]
    [InlineData("binary")]
    [InlineData("other")]
    [InlineData("")]
    public async Task Kind_that_is_not_text_or_folder_is_400(string kind)
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        var id = await NewProject(client);

        var response = await client.PostAsJsonAsync($"/api/projects/{id}/items", new { path = "a.png", kind });

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
    }

    [Fact]
    public async Task Moving_a_folder_into_itself_is_400()
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        var id = await NewProject(client);
        var folder = await Post(client, $"/api/projects/{id}/items", new { path = "d", kind = "folder" });

        var response = await client.PostAsJsonAsync($"/api/items/{Text(folder, "id")}/move", new { path = "d/e" });

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
    }

    [Theory]
    [InlineData(65_536, true)]
    [InlineData(65_537, false)]
    [InlineData(200_000, false)]
    public async Task Body_can_have_64_KB_and_not_more(int bytes, bool taken)
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();
        const string start = """{"name":"Paper","pad":" """;
        var body = start + new string('a', bytes - start.Length - 2) + "\"}";

        var response = await client.PostText("/api/projects", body);

        if (taken)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        else
        {
            await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
        }

        Assert.Equal(taken ? 1 : 0, app.Services.GetRequiredService<ProjectStore>().Projects().Count);
    }

    [Theory]
    [InlineData("/api/projects", "{")]
    [InlineData("/api/projects", "{}")]
    [InlineData("/api/projects", """{"name":1}""")]
    [InlineData("/api/projects", "[]")]
    [InlineData($"/api/projects/{Unknown}/items", """{"path":"a"}""")]
    [InlineData($"/api/items/{Unknown}/move", "")]
    public async Task Body_that_cannot_be_read_is_400(string address, string body)
    {
        using var app = new TestApp();
        var client = app.LoggedInClient();

        var response = await client.PostText(address, body);

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
    }
}
