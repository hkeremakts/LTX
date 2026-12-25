using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>Upload, download and ZIP over HTTP.</summary>
public sealed class FileApiTests : IDisposable
{
    private const string Taken = "This name is already used.";
    private const string NotFound = "Not found. It may have been deleted.";
    private const string Unknown = "0000000000000000";
    private const string PreviewPolicy = "sandbox; default-src 'none'";

    private readonly TestApp _app = new();
    private readonly HttpClient _client;
    private readonly ProjectStore _store;
    private readonly string _project;

    public FileApiTests()
    {
        _client = _app.LoggedInClient();
        _store = _app.Services.GetRequiredService<ProjectStore>();
        _project = _store.CreateProject("Paper").Id;
    }

    public void Dispose()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private string Address(string path, string replace = "false", string? project = null) =>
        $"/api/projects/{project ?? _project}/upload?path={Uri.EscapeDataString(path)}&replace={replace}";

    private Task<HttpResponseMessage> Send(string address, HttpContent content)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return _client.PostAsync(address, content);
    }

    private Task<HttpResponseMessage> Upload(string path, byte[] data, string replace = "false") =>
        Send(Address(path, replace), new ByteArrayContent(data));

    private async Task<JsonElement> Uploaded(string path, byte[] data, string replace = "false")
    {
        var response = await Upload(path, data, replace);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Uploading {path} gave {(int)response.StatusCode}.");
        return await response.Json();
    }

    private async Task<HttpResponseMessage> Fetch(string address)
    {
        var response = await _client.GetAsync(address);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {address} gave {(int)response.StatusCode}.");
        return response;
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values)
        || response.Content.Headers.TryGetValues(name, out values)
            ? string.Join(",", values)
            : null;

    private static void AssertDisposition(HttpResponseMessage response, string type, string name)
    {
        var header = Header(response, "Content-Disposition");
        Assert.True(header is not null, "The answer has no Content-Disposition.");
        Assert.StartsWith(type + ";", header);
        Assert.Contains("filename*=UTF-8''", header);
        Assert.Equal(name, response.Content.Headers.ContentDisposition!.FileNameStar);
    }

    private static string? Note(JsonElement item) =>
        item.TryGetProperty("note", out var note) ? note.GetString() : null;

    // Upload

    [Fact]
    public async Task Upload_answers_with_the_new_item()
    {
        var item = await Uploaded("img/Şekil 1 & 2 #%+.png", [1, 2, 3]);

        Assert.Equal("img/Şekil 1 & 2 #%+.png", item.GetProperty("path").GetString());
        Assert.Equal(_project, item.GetProperty("projectId").GetString());
        Assert.Equal("binary", item.GetProperty("kind").GetString());
        Assert.Equal(3, item.GetProperty("size").GetInt64());
        Assert.Equal([1, 2, 3], _store.ReadBytes(item.GetProperty("id").GetString()!));
        Assert.Null(Note(item));
    }

    [Theory]
    [InlineData("a.tex")]
    [InlineData("a.BIB")]
    [InlineData("a.sty")]
    [InlineData("a.cls")]
    public async Task LaTeX_file_that_is_not_UTF_8_is_stored_with_a_note(string path)
    {
        var item = await Uploaded(path, [(byte)'a', 0xFE]);

        Assert.Equal("binary", item.GetProperty("kind").GetString());
        Assert.Equal("not_utf8", Note(item));
    }

    [Theory]
    [InlineData("a.txt", new byte[] { 0xFE })]
    [InlineData("a.png", new byte[] { 0xFE })]
    [InlineData("a.tex", new byte[] { 0x61 })]
    [InlineData("b.tex", new byte[] { 0x61, 0x00 })]
    public async Task Other_uploads_have_no_note(string path, byte[] data)
    {
        Assert.Null(Note(await Uploaded(path, data)));
    }

    [Fact]
    public async Task Taken_path_is_409_until_replace_is_true()
    {
        await Uploaded("a.png", [1]);

        await Web.AssertError(await Upload("a.png", [2]), HttpStatusCode.Conflict, "taken", Taken);
        var item = await Uploaded("a.png", [2], replace: "true");

        Assert.Equal([2], _store.ReadBytes(item.GetProperty("id").GetString()!));
        Assert.Single(_store.Deleted(_project));
    }

    [Fact]
    public async Task Replace_is_off_when_it_is_left_out()
    {
        await Uploaded("a.png", [1]);

        var response = await Send($"/api/projects/{_project}/upload?path=a.png", new ByteArrayContent([2]));

        await Web.AssertError(response, HttpStatusCode.Conflict, "taken", Taken);
    }

    [Fact]
    public async Task Bad_or_missing_path_is_400()
    {
        await Web.AssertError(await Upload("../a.png", [1]), HttpStatusCode.BadRequest,
            "bad_name", "A name cannot be . or ..");
        var missing = await Send($"/api/projects/{_project}/upload", new ByteArrayContent([1]));
        await Web.AssertError(missing, HttpStatusCode.BadRequest, "bad_name", "A name cannot be empty.");
    }

    [Fact]
    public async Task Upload_into_a_deleted_or_unknown_project_is_404()
    {
        _store.DeleteProject(_project);

        await Web.AssertError(await Upload("a.png", [1]), HttpStatusCode.NotFound, "not_found", NotFound);
        var unknown = await Send(Address("a.png", project: Unknown), new ByteArrayContent([1]));
        await Web.AssertError(unknown, HttpStatusCode.NotFound, "not_found", NotFound);
    }

    [Fact]
    public async Task Exactly_20_MB_works_and_one_byte_more_is_413()
    {
        var data = new byte[ProjectStore.MaxFileBytes + 1];

        await Web.AssertError(await Upload("a.bin", data), HttpStatusCode.RequestEntityTooLarge,
            "too_large", "A file can have at most 20 MB.");
        var item = await Uploaded("a.bin", data[1..]);

        Assert.Equal(ProjectStore.MaxFileBytes, item.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task Body_without_a_length_is_not_read_beyond_the_limit()
    {
        using var body = new Endless(200 * 1024 * 1024);

        var response = await Send(Address("a.bin"), new StreamContent(body));

        await Web.AssertError(response, HttpStatusCode.RequestEntityTooLarge,
            "too_large", "A file can have at most 20 MB.");
        Assert.True(body.Served < 40 * 1024 * 1024, $"The server read {body.Served} bytes, it must stop at 20 MB.");
    }

    [Fact]
    public async Task Full_project_is_413()
    {
        _app.Sql($"UPDATE items SET size = {ProjectStore.MaxProjectBytes} WHERE path = 'main.tex'");

        var response = await Upload("a.bin", [1]);

        await Web.AssertError(response, HttpStatusCode.RequestEntityTooLarge,
            "too_large", "A project can hold at most 300 MB, deleted files included.");
    }

    // Download

    [Theory]
    [InlineData("d/Şekil 1.png", "image/png")]
    [InlineData("a.JPG", "image/jpeg")]
    [InlineData("a.jpeg", "image/jpeg")]
    [InlineData("a.gif", "image/gif")]
    [InlineData("a.webp", "image/webp")]
    public async Task Image_is_shown_inline_in_a_sandbox(string path, string type)
    {
        var item = _store.CreateBinary(_project, path, [1, 2]);

        var response = await Fetch($"/api/items/{item.Id}/content");

        Assert.Equal(type, response.Content.Headers.ContentType?.ToString());
        AssertDisposition(response, "inline", path.Split('/')[^1]);
        Assert.Equal(PreviewPolicy, Header(response, "Content-Security-Policy"));
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        Assert.Equal([1, 2], await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task HTML_inside_a_png_is_only_served_as_an_image()
    {
        var item = _store.CreateBinary(_project, "a.png", Utf8("<script>alert(1)</script>"));

        var response = await Fetch($"/api/items/{item.Id}/content");

        Assert.Equal("image/png", response.Content.Headers.ContentType?.ToString());
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        Assert.Equal(PreviewPolicy, Header(response, "Content-Security-Policy"));
    }

    [Theory]
    [InlineData("a.svg")]
    [InlineData("a.html")]
    [InlineData("Ünlü makale.pdf")]
    [InlineData("a; b=c 100%.bin")]
    public async Task Other_files_are_always_downloads(string name)
    {
        var item = _store.CreateBinary(_project, name, Utf8("<svg/>"));

        var response = await Fetch($"/api/items/{item.Id}/content");

        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.ToString());
        AssertDisposition(response, "attachment", name);
        Assert.Equal(Utf8("<svg/>"), await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Download_1_makes_an_image_a_download()
    {
        var item = _store.CreateBinary(_project, "a.png", [1]);

        var response = await Fetch($"/api/items/{item.Id}/content?download=1");

        AssertDisposition(response, "attachment", "a.png");
        Assert.Equal([1], await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Text_file_is_downloaded_as_its_stored_UTF_8_bytes()
    {
        var item = _store.CreateText(_project, "a.tex", "ğ\nb");

        var response = await Fetch($"/api/items/{item.Id}/content");

        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.ToString());
        AssertDisposition(response, "attachment", "a.tex");
        Assert.Equal(Utf8("ğ\nb"), await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Empty_file_is_downloaded_empty()
    {
        var item = _store.CreateBinary(_project, "a.bin", []);

        var response = await Fetch($"/api/items/{item.Id}/content");

        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Content_of_a_folder_is_400_and_of_a_missing_item_404()
    {
        var folder = _store.CreateFolder(_project, "d");
        var gone = _store.CreateBinary(_project, "a.png", [1]);
        _store.Delete(gone.Id);

        await Web.AssertError(await _client.GetAsync($"/api/items/{folder.Id}/content"),
            HttpStatusCode.BadRequest, "bad_request", Messages.BadRequest);
        await Web.AssertError(await _client.GetAsync($"/api/items/{gone.Id}/content"),
            HttpStatusCode.NotFound, "not_found", NotFound);
        await Web.AssertError(await _client.GetAsync($"/api/items/{Unknown}/content"),
            HttpStatusCode.NotFound, "not_found", NotFound);
    }

    // ZIP

    private static async Task<ZipArchive> Zip(HttpResponseMessage response) =>
        new(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);

    private static byte[] Entry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        Assert.True(entry is not null, $"The ZIP has no entry {name}.");
        using var from = entry.Open();
        using var to = new MemoryStream();
        from.CopyTo(to);
        return to.ToArray();
    }

    [Fact]
    public async Task Zip_holds_all_living_files_with_their_paths_and_the_empty_folders()
    {
        _store.CreateBinary(_project, "img/Şekil.png", [1, 2]);
        _store.CreateText(_project, "ch/one.tex", "ğ");
        _store.CreateFolder(_project, "empty/inner");
        _store.Delete(_store.CreateText(_project, "gone.txt", "x").Id);

        var response = await Fetch($"/api/projects/{_project}/zip");

        Assert.Equal("application/zip", response.Content.Headers.ContentType?.ToString());
        AssertDisposition(response, "attachment", "Paper.zip");
        using var zip = await Zip(response);
        var names = zip.Entries.Select(entry => entry.FullName).ToList();
        Assert.Equal(
            ["CLAUDE.md", "ch/one.tex", "img/Şekil.png", "main.tex"],
            names.Where(name => !name.EndsWith('/')).Order(StringComparer.Ordinal));
        Assert.Contains("empty/inner/", names);
        Assert.Equal([1, 2], Entry(zip, "img/Şekil.png"));
        Assert.Equal(Utf8("ğ"), Entry(zip, "ch/one.tex"));
    }

    [Fact]
    public async Task Zip_is_named_after_the_project()
    {
        _store.RenameProject(_project, "Tez çalışması");

        var response = await Fetch($"/api/projects/{_project}/zip");

        AssertDisposition(response, "attachment", "Tez çalışması.zip");
    }

    [Fact]
    public async Task Zip_leaves_no_temporary_file()
    {
        await Fetch($"/api/projects/{_project}/zip");

        var builds = _app.Services.GetRequiredService<AppPaths>().Builds;
        for (var i = 0; i < 100 && Directory.Exists(builds) && Directory.EnumerateFiles(builds).Any(); i++)
        {
            await Task.Delay(50);
        }

        Assert.Empty(Directory.Exists(builds) ? Directory.GetFiles(builds) : []);
    }

    [Fact]
    public async Task Zip_of_a_deleted_or_unknown_project_is_404()
    {
        _store.DeleteProject(_project);

        await Web.AssertError(await _client.GetAsync($"/api/projects/{_project}/zip"),
            HttpStatusCode.NotFound, "not_found", NotFound);
        await Web.AssertError(await _client.GetAsync($"/api/projects/{Unknown}/zip"),
            HttpStatusCode.NotFound, "not_found", NotFound);
    }

    // Protection

    [Fact]
    public async Task Without_a_session_nothing_is_uploaded_or_downloaded()
    {
        var item = _store.CreateBinary(_project, "a.png", [1]);
        var stranger = _app.Browser();

        foreach (var response in new[]
        {
            await stranger.GetAsync($"/api/items/{item.Id}/content"),
            await stranger.GetAsync($"/api/projects/{_project}/zip"),
            await stranger.PostAsync(Address("b.png"), new ByteArrayContent([1])),
        })
        {
            await Web.AssertError(response, HttpStatusCode.Unauthorized, "login", Messages.Login);
        }

        Assert.Null(_store.Find(_project, "b.png"));
    }

    /// <summary>Zeros with no known length. It counts how many of them were asked for.</summary>
    private sealed class Endless(long length) : Stream
    {
        private long _served;

        public long Served => Interlocked.Read(ref _served);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var now = (int)Math.Min(count, length - Served);
            Array.Clear(buffer, offset, now);
            Interlocked.Add(ref _served, now);
            return now;
        }

        public override void Flush()
        {
            // Nothing is written.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
