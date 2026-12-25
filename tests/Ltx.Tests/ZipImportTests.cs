using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>New project from a ZIP file, over HTTP.</summary>
public sealed class ZipImportTests : IDisposable
{
    private const int Megabyte = 1024 * 1024;
    private const int MostZipBytes = 50 * Megabyte;
    private const int MostFileBytes = 20 * Megabyte;

    private const string Taken = "This name is already used.";
    private const string ZipTooLarge = "A ZIP file can have at most 50 MB.";
    private const string ContentTooLarge = "The content of a ZIP file can have at most 100 MB.";
    private const string TooManyItems = "A project can hold at most 2,000 files and folders.";
    private const string NotZip = "This is not a ZIP file, or it is damaged.";
    private const string HasPassword = "This ZIP file has a password. Make one without a password.";
    private const string NoFiles = "This ZIP file has no files.";
    private const string FileTooLarge = "A file can have at most 20 MB.";
    private const string NotUtf8 = "It cannot be edited until it is saved as UTF-8.";

    private const string Document = "\\documentclass{article}\n\\begin{document}\nHi\n\\end{document}\n";

    private readonly TestApp _app = new();
    private readonly HttpClient _client;
    private readonly ProjectStore _store;
    private readonly LiveDocs _docs;

    public ZipImportTests()
    {
        _client = _app.LoggedInClient();
        _store = _app.Services.GetRequiredService<ProjectStore>();
        _docs = _app.Services.GetRequiredService<LiveDocs>();
    }

    public void Dispose()
    {
        _client.Dispose();
        _app.Dispose();
    }

    // The request and its answer

    private static string Address(string name) => $"/api/projects/zip?name={Uri.EscapeDataString(name)}";

    private async Task<HttpResponseMessage> Send(byte[] zip, string name = "Paper")
    {
        using var content = new ByteArrayContent(zip);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return await _client.PostAsync(Address(name), content);
    }

    private async Task<Imported> Import(byte[] zip, string name = "Paper")
    {
        var response = await Send(zip, name);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"POST /api/projects/zip must answer 200, got {(int)response.StatusCode} {body}");
        var json = JsonDocument.Parse(body).RootElement;
        var project = json.GetProperty("project");
        var notes = json.GetProperty("notes").EnumerateArray()
            .Select(note => (note.GetProperty("path").GetString()!, note.GetProperty("message").GetString()!))
            .ToList();
        return new Imported(
            project.GetProperty("id").GetString()!,
            project.GetProperty("name").GetString()!,
            project.GetProperty("mainFileId").GetString(),
            notes);
    }

    private Task<Imported> Import(params Entry[] entries) => Import(Zip(entries));

    private sealed record Imported(string Id, string Name, string? MainFileId, List<(string Path, string Message)> Notes);

    private List<string> Paths(Imported project) =>
        _store.Items(project.Id).Select(item => item.Path).Order(StringComparer.Ordinal).ToList();

    private static List<string> Sorted(params string[] paths) => paths.Order(StringComparer.Ordinal).ToList();

    private Item ItemAt(Imported project, string path)
    {
        var item = _store.Items(project.Id).SingleOrDefault(one => one.Path == path);
        Assert.True(item is not null, $"'{path}' is missing. There is: {string.Join(", ", Paths(project))}");
        return item;
    }

    private string Text(Imported project, string path) => _docs.Read(ItemAt(project, path).Id).Text;

    private string? MainPath(Imported project) => project.MainFileId is null
        ? null
        : _store.Items(project.Id).Single(item => item.Id == project.MainFileId).Path;

    private int Files()
    {
        var builds = _app.Services.GetRequiredService<AppPaths>().Builds;
        return Directory.Exists(builds) ? Directory.GetFiles(builds, "*", SearchOption.AllDirectories).Length : 0;
    }

    private void AssertNothingLeft(int projects = 0)
    {
        Assert.Equal((long)projects, _app.Sql("SELECT COUNT(*) FROM projects"));
        if (projects == 0)
        {
            Assert.Equal(0L, _app.Sql("SELECT COUNT(*) FROM items"));
            Assert.Equal(0L, _app.Sql("SELECT COUNT(*) FROM blobs"));
            Assert.Equal(0L, _app.Sql("SELECT COUNT(*) FROM snapshots"));
        }

        Assert.True(Files() == 0, "A temporary file was left in the folder of the builds.");
    }

    private async Task AssertRefused(byte[] zip, HttpStatusCode status, string code, string message)
    {
        await Web.AssertError(await Send(zip), status, code, message);
        AssertNothingLeft();
    }

    private Task AssertBadZip(byte[] zip, string message) =>
        AssertRefused(zip, HttpStatusCode.BadRequest, "bad_zip", message);

    private Task AssertTooLarge(byte[] zip, string message) =>
        AssertRefused(zip, HttpStatusCode.RequestEntityTooLarge, "too_large", message);

    // A ZIP file written by hand, so that a test can make one that is wrong.

    private sealed record Entry(string Name, byte[] Data)
    {
        public long Zeros { get; init; } // content of this many zero bytes instead of Data
        public bool Stored { get; init; } // not compressed
        public bool Encrypted { get; init; }
        public uint? ClaimedSize { get; init; }
        public ushort? Method { get; init; }
        public bool Damaged { get; init; } // one byte of the content changes after its checksum was made
    }

    private static Entry InZip(string name, string text = "x") => new(name, Encoding.UTF8.GetBytes(text));

    private static Entry Bytes(string name, params byte[] data) => new(name, data);

    private static Entry Folder(string name) => new(name.EndsWith('/') ? name : name + "/", []) { Stored = true };

    private static Entry Zeros(string name, long length) => new(name, []) { Zeros = length };

    private static byte[] Zip(params Entry[] entries)
    {
        using var zip = new MemoryStream();
        using var writer = new BinaryWriter(zip);
        using var directory = new MemoryStream();
        using var list = new BinaryWriter(directory);
        foreach (var entry in entries)
        {
            var name = Encoding.UTF8.GetBytes(entry.Name);
            var (data, crc, size) = Pack(entry);
            var flags = (ushort)(0x0800 | (entry.Encrypted ? 1 : 0)); // names are UTF-8
            var method = entry.Method ?? (ushort)(entry.Stored ? 0 : 8);
            var offset = (uint)zip.Position;

            writer.Write(0x04034b50u);
            writer.Write((ushort)20);
            writer.Write(flags);
            writer.Write(method);
            writer.Write(0x00210000u); // time and date
            writer.Write(crc);
            writer.Write((uint)data.Length);
            writer.Write(entry.ClaimedSize ?? size);
            writer.Write((ushort)name.Length);
            writer.Write((ushort)0);
            writer.Write(name);
            writer.Write(data);

            list.Write(0x02014b50u);
            list.Write((ushort)20);
            list.Write((ushort)20);
            list.Write(flags);
            list.Write(method);
            list.Write(0x00210000u);
            list.Write(crc);
            list.Write((uint)data.Length);
            list.Write(entry.ClaimedSize ?? size);
            list.Write((ushort)name.Length);
            list.Write((ushort)0); // extra
            list.Write((ushort)0); // comment
            list.Write((ushort)0); // disk
            list.Write((ushort)0); // internal attributes
            list.Write(0u); // external attributes
            list.Write(offset);
            list.Write(name);
        }

        var start = (uint)zip.Position;
        writer.Write(directory.ToArray());
        writer.Write(0x06054b50u);
        writer.Write(0u); // disks
        writer.Write((ushort)entries.Length);
        writer.Write((ushort)entries.Length);
        writer.Write((uint)directory.Length);
        writer.Write(start);
        writer.Write((ushort)0);
        writer.Flush();
        return zip.ToArray();
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(number =>
    {
        var value = (uint)number;
        for (var bit = 0; bit < 8; bit++)
        {
            value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320u : value >> 1;
        }

        return value;
    }).ToArray();

    private static (byte[] Data, uint Crc, uint Size) Pack(Entry entry)
    {
        using var packed = new MemoryStream();
        var crc = uint.MaxValue;
        long size = 0;
        using (Stream target = entry.Stored
            ? new MemoryStream()
            : new DeflateStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            void Add(ReadOnlySpan<byte> bytes)
            {
                foreach (var one in bytes)
                {
                    crc = CrcTable[(byte)(crc ^ one)] ^ (crc >> 8);
                }

                size += bytes.Length;
                (entry.Stored ? packed : target).Write(bytes);
            }

            Add(entry.Data);
            var zeros = new byte[65536];
            for (var left = entry.Zeros; left > 0; left -= zeros.Length)
            {
                Add(zeros.AsSpan(0, (int)Math.Min(left, zeros.Length)));
            }
        }

        var data = packed.ToArray();
        if (entry.Damaged)
        {
            data[data.Length / 2] ^= 0x55;
        }

        return (data, ~crc, (uint)size);
    }

    // The result

    [Fact]
    public async Task Import_answers_with_the_new_project_and_no_notes()
    {
        var project = await Import(Zip(InZip("main.tex", Document)), "My thesis");

        Assert.Equal("My thesis", project.Name);
        Assert.Empty(project.Notes);
        var stored = Assert.Single(_store.Projects());
        Assert.Equal(project.Id, stored.Id);
        Assert.Equal(stored.MainFileId, project.MainFileId);
        Assert.Equal(Document, Text(project, "main.tex"));
        Assert.Equal(0, Files());
    }

    // Rule 1 and the errors of the name

    [Fact]
    public async Task Taken_name_is_refused_also_with_other_case()
    {
        _store.CreateProject("Paper");

        var response = await Send(Zip(InZip("main.tex")), "PAPER");

        await Web.AssertError(response, HttpStatusCode.Conflict, "taken", Taken);
        AssertNothingLeft(projects: 1);
    }

    [Theory]
    [InlineData("", "A name cannot be empty.")]
    [InlineData("a/b", "A name cannot contain < > : \" \\ | ? *")]
    [InlineData("CON", "Windows reserves this name.")]
    public async Task Bad_name_is_refused(string name, string message)
    {
        var response = await Send(Zip(InZip("main.tex")), name);

        await Web.AssertError(response, HttpStatusCode.BadRequest, "bad_name", message);
        AssertNothingLeft();
    }

    [Theory]
    [InlineData("Old", HttpStatusCode.Conflict, "taken")]
    [InlineData("a.", HttpStatusCode.BadRequest, "bad_name")]
    public async Task Bad_or_taken_name_is_refused_before_the_body_is_read(
        string name, HttpStatusCode status, string code)
    {
        _store.CreateProject("Old");
        using var body = new TestBody(Zip(InZip("main.tex")));

        var answer = await Raw(body, name);

        Assert.Equal(((int)status, code), (answer.Status, answer.Code));
        Assert.True(body.Reads == 0, "The body was read although the name is refused.");
    }

    [Fact]
    public async Task Name_that_is_taken_during_the_upload_is_refused()
    {
        using var body = new TestBody(Zip(InZip("other.txt")))
        {
            AtEnd = () => _store.CreateProject("Paper"),
        };

        var answer = await Raw(body);

        Assert.Equal((409, "taken", Taken), (answer.Status, answer.Code, answer.Message));
        AssertNothingLeft(projects: 1);
        Assert.Equal(2L, _app.Sql("SELECT COUNT(*) FROM items")); // only those of the other project
    }

    // Errors of the file

    [Theory]
    [InlineData("")]
    [InlineData("This is not a ZIP file at all, only some text that is long enough.")]
    public async Task Body_that_is_not_a_ZIP_is_refused(string body) =>
        await AssertBadZip(Encoding.UTF8.GetBytes(body), NotZip);

    [Fact]
    public async Task ZIP_that_is_cut_off_is_refused()
    {
        var zip = Zip(InZip("main.tex", Document));

        await AssertBadZip(zip[..(zip.Length / 2)], NotZip);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Damaged_entry_in_the_middle_leaves_nothing_behind(bool stored)
    {
        var text = string.Concat(Enumerable.Range(0, 500).Select(number => $"line {number}\n"));
        var damaged = InZip("b.txt", text) with { Damaged = true, Stored = stored };

        await AssertBadZip(Zip(InZip("a.txt"), damaged, InZip("c.txt")), NotZip);
    }

    [Fact]
    public async Task Entry_with_an_unknown_compression_is_refused_as_damaged() =>
        await AssertBadZip(Zip(InZip("a.txt"), InZip("b.txt") with { Method = 97 }), NotZip);

    [Fact]
    public async Task Encrypted_file_is_refused() =>
        await AssertBadZip(Zip(InZip("main.tex"), InZip("secret.txt") with { Encrypted = true }), HasPassword);

    [Fact]
    public async Task ZIP_with_no_entry_has_no_files() => await AssertBadZip(Zip(), NoFiles);

    [Theory]
    [InlineData("figures/")]
    [InlineData("__MACOSX/a.tex")]
    [InlineData(".git/config")]
    [InlineData("paper/.DS_Store")]
    [InlineData("../a.tex")]
    public async Task ZIP_without_a_file_to_import_has_no_files(string only) =>
        await AssertBadZip(Zip(only.EndsWith('/') ? Folder(only) : InZip(only)), NoFiles);

    [Fact]
    public async Task ZIP_whose_only_file_is_over_20_MB_has_no_files() =>
        await AssertBadZip(Zip(Folder("figures"), Zeros("big.bin", MostFileBytes + 1)), NoFiles);

    // Rule 2: left out without a note

    [Fact]
    public async Task Files_of_the_computer_and_of_git_are_left_out_without_a_note()
    {
        var project = await Import(
            InZip("main.tex", Document),
            Folder("__MACOSX"),
            InZip("__MACOSX/._main.tex"),
            InZip("a/__macosx/b.txt"),
            InZip(".git/config"),
            InZip("a/.GIT/HEAD"),
            InZip(".DS_Store"),
            InZip("a/.ds_store"),
            InZip("a/b/Thumbs.db"),
            InZip("a/THUMBS.DB"),
            InZip("Desktop.ini"),
            InZip("a/keep.txt"),
            InZip(".gitignore"));

        Assert.Empty(project.Notes);
        Assert.Equal(Sorted("main.tex", "CLAUDE.md", "a", "a/keep.txt", ".gitignore"), Paths(project));
    }

    // Rule 3: the top folder

    [Fact]
    public async Task Single_folder_around_everything_is_dropped()
    {
        var project = await Import(
            Folder("paper"),
            InZip("paper/main.tex", Document),
            InZip("paper/img/a.png"),
            InZip("__MACOSX/paper/._main.tex"),
            InZip(".DS_Store"));

        Assert.Equal(Sorted("main.tex", "CLAUDE.md", "img", "img/a.png"), Paths(project));
        Assert.Equal("main.tex", MainPath(project));
    }

    [Fact]
    public async Task Folders_inside_each_other_are_all_dropped()
    {
        var project = await Import(InZip("a/b/c/main.tex", Document), Folder("a/b/c/empty"));

        Assert.Equal(Sorted("main.tex", "CLAUDE.md", "empty"), Paths(project));
    }

    [Theory]
    [InlineData("readme.txt")]
    [InlineData("other/b.txt")]
    [InlineData("other/")]
    public async Task Folder_with_something_beside_it_is_kept(string beside)
    {
        var project = await Import(
            InZip("paper/main.tex", Document), beside.EndsWith('/') ? Folder(beside) : InZip(beside));

        Assert.Contains("paper/main.tex", Paths(project));
    }

    [Fact]
    public async Task Backslash_counts_as_slash_and_a_leading_dot_slash_is_dropped()
    {
        var project = await Import(InZip("./main.tex", Document), InZip("img\\a.png"), InZip(".\\b.txt"));

        Assert.Empty(project.Notes);
        Assert.Equal(Sorted("main.tex", "CLAUDE.md", "img", "img/a.png", "b.txt"), Paths(project));
    }

    // Rule 4: left out with a note

    [Theory]
    [InlineData("../x.txt", "A name cannot be . or ..")]
    [InlineData("/x.txt", "A name cannot be empty.")]
    [InlineData("a/../x.txt", "A name cannot be . or ..")]
    [InlineData("what?.txt", "A name cannot contain < > : \" \\ | ? *")]
    [InlineData("aux.tex", "Windows reserves this name.")]
    public async Task Path_that_is_not_allowed_is_left_out_with_a_note(string path, string message)
    {
        var project = await Import(InZip("main.tex", Document), InZip(path));

        Assert.Equal([(path, message)], project.Notes);
        Assert.Equal(Sorted("main.tex", "CLAUDE.md"), Paths(project));
    }

    [Fact]
    public async Task File_over_20_MB_is_left_out_with_a_note()
    {
        var project = await Import(
            InZip("paper/main.tex", Document),
            Zeros("paper/big.bin", MostFileBytes + 1),
            Zeros("paper/fits.bin", MostFileBytes));

        Assert.Equal([("big.bin", FileTooLarge)], project.Notes);
        Assert.Equal(Sorted("main.tex", "CLAUDE.md", "fits.bin"), Paths(project));
        Assert.Equal(MostFileBytes, ItemAt(project, "fits.bin").Size);
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData("A.TXT")]
    public async Task Path_that_exists_already_is_left_out_and_the_first_one_stays(string second)
    {
        var project = await Import(InZip("a.txt", "first"), InZip(second, "second"));

        Assert.Equal([(second, Taken)], project.Notes);
        Assert.Equal("first", Text(project, "a.txt"));
    }

    [Theory]
    [InlineData("data", "data/b.txt")]
    [InlineData("data/b.txt", "data")]
    public async Task File_where_a_folder_is_needed_is_left_out_with_a_note(string first, string second)
    {
        var project = await Import(InZip(first), InZip(second), InZip("main.tex", Document));

        Assert.Equal([(second, Taken)], project.Notes);
        var kept = first == "data"
            ? Sorted("main.tex", "CLAUDE.md", "data")
            : Sorted("main.tex", "CLAUDE.md", "data", "data/b.txt");
        Assert.Equal(kept, Paths(project));
    }

    [Fact]
    public async Task Folder_that_is_listed_twice_is_no_problem()
    {
        var project = await Import(InZip("main.tex", Document), Folder("img"), Folder("img"), InZip("img/a.png"));

        Assert.Empty(project.Notes);
        Assert.Equal(Sorted("main.tex", "CLAUDE.md", "img", "img/a.png"), Paths(project));
    }

    // Rule 5: how files are stored

    [Fact]
    public async Task Files_are_stored_as_text_or_binary_as_an_upload_does()
    {
        var project = await Import(
            Bytes("main.tex", [0xEF, 0xBB, 0xBF, (byte)'a', (byte)'\r', (byte)'\n', (byte)'b', (byte)'\r']),
            Bytes("a.png", 1, 0, 2),
            Bytes("zero.txt", (byte)'a', 0));

        Assert.Empty(project.Notes);
        Assert.Equal("text", ItemAt(project, "main.tex").Kind);
        Assert.Equal("a\nb\n", Text(project, "main.tex"));
        Assert.Equal("binary", ItemAt(project, "a.png").Kind);
        Assert.Equal([1, 0, 2], _store.ReadBytes(ItemAt(project, "a.png").Id));
        Assert.Equal("binary", ItemAt(project, "zero.txt").Kind);
    }

    [Fact]
    public async Task LaTeX_file_that_is_not_UTF_8_is_stored_with_a_note()
    {
        var project = await Import(InZip("main.tex", Document), Bytes("old.bib", (byte)'a', 0xFE));

        Assert.Equal([("old.bib", NotUtf8)], project.Notes);
        Assert.Equal("binary", ItemAt(project, "old.bib").Kind);
        Assert.Equal([(byte)'a', 0xFE], _store.ReadBytes(ItemAt(project, "old.bib").Id));
    }

    [Fact]
    public async Task Empty_folders_are_kept()
    {
        var project = await Import(InZip("main.tex", Document), Folder("figures"), Folder("a/b"));

        Assert.Equal(Sorted("main.tex", "CLAUDE.md", "figures", "a", "a/b"), Paths(project));
        Assert.Equal("folder", ItemAt(project, "figures").Kind);
    }

    // Rule 6: the main file

    [Theory]
    [InlineData("main.tex")]
    [InlineData("Main.TEX")]
    public async Task Main_tex_with_a_document_class_is_the_main_file(string main)
    {
        var project = await Import(InZip("a.tex", Document), InZip(main, Document));

        Assert.Equal(main, MainPath(project));
    }

    [Theory]
    [InlineData("\\documentclass{article}")]
    [InlineData("\\documentstyle{article}")]
    [InlineData("  \\documentclass[12pt]{book} % the class")]
    [InlineData("50\\% done \\documentclass{article}")]
    public async Task First_file_by_path_with_a_document_class_is_the_main_file(string line)
    {
        var project = await Import(
            InZip("main.tex", "Only a part.\n"),
            InZip("c.tex", Document),
            InZip("b.tex", "% a comment\n" + line + "\n"),
            InZip("a.tex", "no class\n"));

        Assert.Equal("b.tex", MainPath(project));
    }

    [Theory]
    [InlineData("% \\documentclass{article}")]
    [InlineData("text % then \\documentclass{article}")]
    [InlineData("a line break\\\\% \\documentclass{article}")]
    public async Task Document_class_in_a_comment_does_not_count(string line)
    {
        var project = await Import(InZip("a.tex", line + "\n"), InZip("b.tex", Document));

        Assert.Equal("b.tex", MainPath(project));
    }

    [Theory]
    [InlineData("main.tex", "main.tex", "a.tex")]
    [InlineData("MAIN.tex", "a.tex", "MAIN.tex")]
    [InlineData("only.tex", "only.tex", "notes.txt")]
    public async Task Without_a_document_class_main_tex_or_the_only_tex_file_is_the_main_file(
        string expected, string first, string second)
    {
        var project = await Import(InZip(first, "text\n"), InZip(second, "text\n"));

        Assert.Equal(expected, MainPath(project));
    }

    [Theory]
    [InlineData("a.tex", "b.tex")]
    [InlineData("notes.txt", "chapters/main.tex")]
    public async Task Otherwise_the_project_has_no_main_file(string first, string second)
    {
        var project = await Import(InZip(first, "text\n"), InZip(second, "text\n"));

        Assert.Null(project.MainFileId);
        Assert.Null(Assert.Single(_store.Projects()).MainFileId);
    }

    [Fact]
    public async Task File_that_is_not_text_is_not_the_main_file()
    {
        var project = await Import(Bytes("main.tex", (byte)'a', 0xFE), InZip("other.tex", "text\n"));

        Assert.Equal("other.tex", MainPath(project));
    }

    // Rule 7: CLAUDE.md

    [Fact]
    public async Task Usual_CLAUDE_md_is_added()
    {
        var usual = _store.CreateProject("Usual").Id;
        var expected = _docs.Read(_store.Find(usual, "CLAUDE.md")!.Id).Text;

        var project = await Import(InZip("main.tex", Document), InZip("sub/CLAUDE.md", "deeper"));

        Assert.Equal(expected, Text(project, "CLAUDE.md"));
        Assert.Equal("deeper", Text(project, "sub/CLAUDE.md"));
    }

    [Theory]
    [InlineData("CLAUDE.md")]
    [InlineData("claude.MD")]
    public async Task Own_CLAUDE_md_stays(string name)
    {
        var project = await Import(InZip("main.tex", Document), InZip(name, "own rules"));

        Assert.Equal(Sorted("main.tex", name), Paths(project));
        Assert.Equal("own rules", Text(project, name));
        Assert.Empty(project.Notes);
    }

    // The number of items

    private static Entry[] Many(int count) =>
        Enumerable.Range(0, count).Select(number => InZip($"f{number:D5}.txt") with { Stored = true }).ToArray();

    [Theory]
    [InlineData(1999, true)]
    [InlineData(2000, false)]
    public async Task CLAUDE_md_is_added_only_if_it_fits(int files, bool added)
    {
        var project = await Import(Many(files));

        var paths = Paths(project);
        Assert.Equal(2000, paths.Count);
        Assert.Equal(added, paths.Contains("CLAUDE.md"));
        Assert.Empty(project.Notes);
    }

    [Fact]
    public async Task More_than_2000_files_are_refused() => await AssertTooLarge(Zip(Many(2001)), TooManyItems);

    [Fact]
    public async Task Folders_count_as_items()
    {
        var files = Enumerable.Range(0, 1000).Select(number => InZip($"d{number:D4}/a.txt") with { Stored = true });

        await AssertTooLarge(Zip([.. files, InZip("one.txt")]), TooManyItems);
    }

    [Fact]
    public async Task ZIP_with_20000_entries_is_read()
    {
        var entries = Enumerable.Range(0, 19999).Select(number => InZip($"__MACOSX/{number}") with { Stored = true });

        var project = await Import([.. entries, InZip("main.tex", Document)]);

        Assert.Equal(Sorted("main.tex", "CLAUDE.md"), Paths(project));
    }

    [Fact]
    public async Task ZIP_with_more_than_20000_entries_is_refused_before_anything_is_unpacked()
    {
        var entries = Enumerable.Range(0, 20000).Select(number => InZip($"__MACOSX/{number}") with { Stored = true });
        var damaged = InZip("main.tex", Document) with { Damaged = true };

        await AssertTooLarge(Zip([damaged, .. entries]), TooManyItems);
    }

    // Rule 8: limits hold for what is really there

    private static Entry[] FiveFullFiles() =>
        Enumerable.Range(0, 5).Select(number => Zeros($"{number}.bin", MostFileBytes)).ToArray();

    [Fact]
    public async Task Content_of_exactly_100_MB_is_imported()
    {
        var project = await Import(FiveFullFiles());

        Assert.Empty(project.Notes);
        Assert.Equal(6, Paths(project).Count);
    }

    [Fact]
    public async Task Content_over_100_MB_is_refused() =>
        await AssertTooLarge(Zip([.. FiveFullFiles(), InZip("one.txt")]), ContentTooLarge);

    [Fact]
    public async Task Small_ZIP_that_unpacks_to_very_much_is_refused_quickly()
    {
        var zip = Zip(InZip("main.tex", Document), Zeros("bomb.bin", 512L * Megabyte));
        var time = Stopwatch.StartNew();

        await AssertTooLarge(zip, ContentTooLarge);

        Assert.True(time.Elapsed < TimeSpan.FromSeconds(30), $"It took {time.Elapsed.TotalSeconds:F0} seconds.");
    }

    [Fact]
    public async Task Entry_with_more_content_than_it_claims_is_refused()
    {
        var entry = InZip("a.txt", "This is much longer than five bytes.") with { ClaimedSize = 5 };

        await AssertBadZip(Zip(InZip("main.tex", Document), entry), NotZip);
    }

    [Fact]
    public async Task Bomb_that_claims_to_be_small_is_refused()
    {
        var zip = Zip(InZip("main.tex", Document), Zeros("bomb.bin", 200L * Megabyte) with { ClaimedSize = 10 });

        var response = await Send(zip);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge,
            $"Expected bad_zip or too_large, got {(int)response.StatusCode} {body}");
        var json = JsonDocument.Parse(body).RootElement;
        Assert.Contains(json.GetProperty("message").GetString(), new[] { NotZip, ContentTooLarge });
        AssertNothingLeft();
    }

    [Fact]
    public async Task Claimed_size_alone_does_not_make_the_content_too_large()
    {
        var entry = InZip("a.txt", "short") with { ClaimedSize = 500u * Megabyte };

        var response = await Send(Zip(entry));

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest,
            $"Only what is really there counts, but got {(int)response.StatusCode} {body}");
    }

    // The size of the ZIP, the temporary file and a broken connection

    [Fact]
    public async Task ZIP_over_50_MB_is_refused()
    {
        using var body = new TestBody([]) { Zeros = MostZipBytes + 1 };

        var answer = await Raw(body);

        Assert.Equal((413, "too_large", ZipTooLarge), (answer.Status, answer.Code, answer.Message));
        AssertNothingLeft();
    }

    [Fact]
    public async Task Body_of_exactly_50_MB_is_not_too_large()
    {
        using var body = new TestBody([]) { Zeros = MostZipBytes };

        var answer = await Raw(body);

        Assert.Equal((400, "bad_zip", NotZip), (answer.Status, answer.Code, answer.Message));
        AssertNothingLeft();
    }

    [Fact]
    public async Task Limit_of_the_server_that_is_reached_gives_the_message_for_the_ZIP()
    {
        using var body = new TestBody(new byte[100])
        {
            AtEnd = () => throw new BadHttpRequestException(
                "Request body too large.", StatusCodes.Status413PayloadTooLarge),
        };

        var answer = await Raw(body);

        Assert.Equal((413, "too_large", ZipTooLarge), (answer.Status, answer.Code, answer.Message));
        AssertNothingLeft();
    }

    [Fact]
    public async Task Body_is_kept_in_a_file_while_it_is_read()
    {
        var during = 0;
        using var body = new TestBody([]) { Zeros = 3 * Megabyte, AtEnd = () => during = Files() };

        await Raw(body);

        Assert.True(during == 1, $"While the body is read, there must be one file in AppPaths.Builds, not {during}.");
        Assert.Equal(0, Files());
    }

    [Fact]
    public async Task Connection_that_breaks_during_the_upload_leaves_nothing_behind()
    {
        var zip = Zip(InZip("main.tex", Document));
        using var body = new TestBody(zip[..(zip.Length / 2)])
        {
            AtEnd = () => throw new IOException("The client has gone."),
        };

        try
        {
            await Raw(body);
        }
        catch (IOException)
        {
            // Nobody is there to get an answer.
        }

        Assert.True(body.Reads > 0, "The body was never read.");
        AssertNothingLeft();
    }

    // Rule 10: the limits of the server

    [Fact]
    public async Task Only_this_endpoint_raises_the_limit_of_the_server()
    {
        var zip = new BodySize();
        var other = new BodySize();
        using var body = new TestBody(Zip(InZip("main.tex", Document)));
        using var json = new TestBody(Encoding.UTF8.GetBytes("""{"name":"Other"}"""));

        var answer = await Raw(body, "Paper", zip);
        await Raw(json, "Other", other, "/api/projects", "application/json");

        Assert.Equal(200, answer.Status);
        Assert.InRange(zip.MaxRequestBodySize ?? 0, MostZipBytes, 53477376);
        Assert.Equal(BodySize.Usual, other.MaxRequestBodySize);
    }

    [Fact]
    public async Task Limit_that_cannot_be_changed_does_not_stop_the_import()
    {
        using var body = new TestBody(Zip(InZip("main.tex", Document)));

        var answer = await Raw(body, "Paper", new BodySize { IsReadOnly = true });

        Assert.Equal(200, answer.Status);
    }

    [Fact]
    public void Server_lets_a_file_that_is_a_little_too_large_reach_the_app()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Ltx.slnx")))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        var config = XDocument.Load(Path.Combine(folder.FullName, "hosting", "web.config"));

        var limit = config.Descendants("requestLimits").Single().Attribute("maxAllowedContentLength")?.Value;

        Assert.Equal("53477376", limit);
    }

    // Rule 11: session and origin

    [Theory]
    [InlineData(false, "https://localhost", HttpStatusCode.Unauthorized, "login")]
    [InlineData(true, "https://evil.example", HttpStatusCode.Forbidden, "origin")]
    public async Task Import_needs_a_session_and_the_own_origin(
        bool signedIn, string origin, HttpStatusCode status, string code)
    {
        using var stranger = signedIn ? _app.LoggedInClient() : _app.Browser();
        stranger.DefaultRequestHeaders.Remove("Origin");
        stranger.DefaultRequestHeaders.Add("Origin", origin);
        using var content = new ByteArrayContent(Zip(InZip("main.tex")));

        var refused = await stranger.PostAsync(Address("Foreign"), content);

        Assert.Equal(status, refused.StatusCode);
        Assert.Equal(code, (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        AssertNothingLeft();
        await Import(InZip("main.tex")); // the same request is fine from the page
    }

    // Edge cases

    [Fact]
    public async Task ZIP_made_by_Download_as_ZIP_gives_the_same_files()
    {
        var old = _store.CreateProject("Old").Id;
        _store.CreateText(old, "bölümler/giriş.tex", "Şimdi başlıyoruz.\n");
        _store.CreateBinary(old, "resim/ığ.png", [1, 2, 3, 0, 255]);
        _store.CreateFolder(old, "boş");
        var zip = await _client.GetByteArrayAsync($"/api/projects/{old}/zip");

        var project = await Import(zip, "New");

        Assert.Empty(project.Notes);
        var before = _store.Items(old);
        Assert.Equal(before.Select(item => (item.Path, item.Kind, item.Size)).Order(),
            _store.Items(project.Id).Select(item => (item.Path, item.Kind, item.Size)).Order());
        foreach (var item in before.Where(one => one.Kind == "text"))
        {
            Assert.Equal(_docs.Read(item.Id).Text, Text(project, item.Path));
        }

        Assert.Equal([1, 2, 3, 0, 255], _store.ReadBytes(ItemAt(project, "resim/ığ.png").Id));
        Assert.Equal("main.tex", MainPath(project));
    }

    [Fact]
    public async Task Turkish_names_stay_and_names_in_NFD_become_NFC()
    {
        const string composed = "Şekil/çığ İÖÜ.png";

        var project = await Import(
            InZip("main.tex", Document), InZip(composed.Normalize(NormalizationForm.FormD)));

        Assert.Empty(project.Notes);
        Assert.Contains(composed.Normalize(NormalizationForm.FormC), Paths(project));
    }

    // A request whose body, features and failures the test controls

    private async Task<(int Status, string? Code, string? Message)> Raw(
        Stream body,
        string name = "Paper",
        BodySize? limit = null,
        string path = "/api/projects/zip",
        string type = "application/octet-stream")
    {
        var token = (await _app.Browser().Login(_app.Password)).Token();
        var context = await _app.Server.SendAsync(request =>
        {
            request.Request.Method = "POST";
            request.Request.Scheme = "https";
            request.Request.Host = new HostString("localhost");
            request.Request.Path = path;
            request.Request.QueryString = QueryString.Create("name", name);
            request.Request.ContentType = type;
            request.Request.Headers.Origin = "https://localhost";
            request.Request.Headers.Cookie = $"{Auth.CookieName}={token}";
            request.Request.Body = body;
            if (limit is not null)
            {
                request.Features.Set<IHttpMaxRequestBodySizeFeature>(limit);
            }
        });
        using var reader = new StreamReader(context.Response.Body);
        var text = await reader.ReadToEndAsync();
        var status = context.Response.StatusCode;
        if (status == 200 || !text.StartsWith('{'))
        {
            return (status, null, null);
        }

        var json = JsonDocument.Parse(text).RootElement;
        return (status, json.GetProperty("error").GetString(), json.GetProperty("message").GetString());
    }

    private sealed class BodySize : IHttpMaxRequestBodySizeFeature
    {
        public const long Usual = 30_000_000;

        private long? _size = Usual;

        public bool IsReadOnly { get; init; }

        public long? MaxRequestBodySize
        {
            get => _size;
            set => _size = IsReadOnly ? throw new InvalidOperationException("The limit is read-only.") : value;
        }
    }

    /// <summary>The data, then the zeros, then AtEnd. It does not tell its length.</summary>
    private sealed class TestBody(byte[] data) : Stream
    {
        private long _position;
        private bool _ended;

        public long Zeros { get; init; }

        public Action? AtEnd { get; init; }

        public int Reads { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Next(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Next(buffer.Span));

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Next(buffer.AsSpan(offset, count)));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Next(Span<byte> buffer)
        {
            Reads++;
            var count = (int)Math.Min(buffer.Length, data.Length + Zeros - _position);
            if (count == 0)
            {
                if (!_ended)
                {
                    _ended = true;
                    AtEnd?.Invoke();
                }

                return 0;
            }

            buffer[..count].Clear();
            if (_position < data.Length)
            {
                data.AsSpan((int)_position, (int)Math.Min(count, data.Length - _position)).CopyTo(buffer);
            }

            _position += count;
            return count;
        }
    }
}
