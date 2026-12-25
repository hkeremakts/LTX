using System.Text;
using Microsoft.Extensions.Time.Testing;

namespace Ltx.Tests;

/// <summary>Uploaded files in the database.</summary>
public sealed class FileStoreTests : IDisposable
{
    private const string Taken = "This name is already used.";
    private const string NotFound = "Not found. It may have been deleted.";
    private const string BadRequest = "The request could not be read.";
    private const string FileTooLarge = "A file can have at most 20 MB.";
    private const string ProjectTooLarge = "A project can hold at most 300 MB, deleted files included.";

    private readonly string _folder = Directory.CreateTempSubdirectory("ltx-files-").FullName;
    private readonly Db _db;
    private readonly ProjectStore _store;
    private readonly string _project;

    public FileStoreTests()
    {
        _db = new Db(new AppPaths(_folder, "fixed", "dev"));
        _store = new ProjectStore(_db, new FakeTimeProvider());
        _project = _store.CreateProject("Paper").Id;
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private string ReadText(string itemId) => new LiveDocs(_db, _store, new FakeTimeProvider()).Read(itemId).Text;

    private static void Fails(string code, string message, Action action)
    {
        var error = Assert.Throws<StoreException>(action);
        Assert.Equal(code, error.Code);
        Assert.Equal(message, error.Message);
    }

    private Item Upload(string path, byte[] data, bool replace = false) =>
        _store.Upload(_project, path, data, replace);

    private string[] Paths() => _store.Items(_project).Select(item => item.Path).ToArray();

    private long Scalar(string sql)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// The project size is the sum of items.size, so a large size of one row stands for much data.
    /// </summary>
    private void LeaveRoom(long bytes)
    {
        var main = _store.Find(_project, "main.tex")!.Id;
        Scalar($"UPDATE items SET size = 0 WHERE id = '{main}' RETURNING size");
        var used = Scalar($"SELECT sum(size) FROM items WHERE project_id = '{_project}'");
        var size = ProjectStore.MaxProjectBytes - used - bytes;
        Scalar($"UPDATE items SET size = {size} WHERE id = '{main}' RETURNING size");
    }

    [Fact]
    public void Limits_are_20_MB_per_file_and_300_MB_per_project()
    {
        Assert.Equal(20 * 1024 * 1024, ProjectStore.MaxFileBytes);
        Assert.Equal(300L * 1024 * 1024, ProjectStore.MaxProjectBytes);
    }

    // Creating and reading

    [Fact]
    public void Binary_file_keeps_its_bytes()
    {
        byte[] data = [0, 1, 2, 255];

        var item = _store.CreateBinary(_project, "img/a.png", data);

        Assert.Equal(new Item(item.Id, _project, "img/a.png", "binary", 4), item);
        Assert.Equal(data, _store.ReadBytes(item.Id));
        Assert.Equal(["CLAUDE.md", "img", "img/a.png", "main.tex"], Paths());
    }

    [Fact]
    public void CreateBinary_stays_binary_even_with_a_text_ending() =>
        Assert.Equal("binary", _store.CreateBinary(_project, "a.tex", Utf8("x")).Kind);

    [Fact]
    public void Empty_binary_file_is_allowed()
    {
        var item = Upload("a.png", []);

        Assert.Equal("binary", item.Kind);
        Assert.Equal(0, item.Size);
        Assert.Empty(_store.ReadBytes(item.Id));
    }

    [Fact]
    public void Uploaded_text_file_is_stored_as_text_without_BOM_and_with_line_feeds()
    {
        byte[] data = [0xEF, 0xBB, 0xBF, .. Utf8("ğ\r\nb\r\n")];

        var item = Upload("refs.bib", data);

        Assert.Equal("text", item.Kind);
        Assert.Equal(5, item.Size);
        Assert.Equal("ğ\nb\n", ReadText(item.Id));
    }

    [Fact]
    public void Empty_tex_file_is_an_empty_text()
    {
        var item = Upload("a.tex", []);

        Assert.Equal("text", item.Kind);
        Assert.Equal("", ReadText(item.Id));
    }

    [Fact]
    public void Text_file_that_is_not_UTF_8_is_stored_as_binary_with_the_same_bytes()
    {
        byte[] data = [(byte)'a', 0xFE, 13, 10];

        var item = Upload("a.tex", data);

        Assert.Equal("binary", item.Kind);
        Assert.Equal(data, _store.ReadBytes(item.Id));
    }

    [Fact]
    public void Text_over_the_text_limit_is_stored_as_binary()
    {
        var item = Upload("a.txt", Utf8(new string('a', 2_000_001)));

        Assert.Equal("binary", item.Kind);
        Assert.Equal(2_000_001, item.Size);
    }

    [Fact]
    public void Zip_file_is_stored_as_it_is()
    {
        var item = Upload("a.zip", Utf8("PK"));

        Assert.Equal("binary", item.Kind);
        Assert.Equal(["CLAUDE.md", "a.zip", "main.tex"], Paths());
    }

    [Fact]
    public void ReadBytes_of_a_text_file_or_a_folder_is_refused()
    {
        var main = _store.Find(_project, "main.tex")!;
        var folder = _store.CreateFolder(_project, "d");

        Fails("bad_request", BadRequest, () => _store.ReadBytes(main.Id));
        Fails("bad_request", BadRequest, () => _store.ReadBytes(folder.Id));
    }

    [Fact]
    public void ReadBytes_of_an_unknown_or_deleted_file_is_not_found()
    {
        var item = Upload("a.png", [1]);
        _store.Delete(item.Id);

        Fails("not_found", NotFound, () => _store.ReadBytes(item.Id));
        Fails("not_found", NotFound, () => _store.ReadBytes("0000000000000000"));
    }

    [Fact]
    public void Moved_and_restored_binary_files_keep_their_bytes()
    {
        var item = Upload("a.png", [1, 2]);

        _store.Move(item.Id, "d/b.png");
        _store.Delete(item.Id);
        _store.Restore(item.Id);

        Assert.Equal([1, 2], _store.ReadBytes(item.Id));
    }

    // Refusals

    [Fact]
    public void Bad_path_is_refused()
    {
        Fails("bad_name", "A name cannot be . or ..", () => Upload("../a.png", [1]));
        Fails("bad_name", "A name cannot be . or ..", () => _store.CreateBinary(_project, "../a.png", [1]));
    }

    [Fact]
    public void Upload_into_a_deleted_project_is_not_found()
    {
        _store.DeleteProject(_project);

        Fails("not_found", NotFound, () => Upload("a.png", [1]));
        Fails("not_found", NotFound, () => _store.CreateBinary(_project, "a.png", [1]));
    }

    [Fact]
    public void Same_upload_twice_is_taken_the_second_time()
    {
        var first = Upload("a.png", [1]);

        Fails("taken", Taken, () => Upload("A.PNG", [2]));
        Fails("taken", Taken, () => _store.CreateBinary(_project, "a.png", [2]));

        Assert.Equal([1], _store.ReadBytes(first.Id));
    }

    [Fact]
    public void Folder_is_never_replaced()
    {
        _store.CreateText(_project, "d/x.txt", "x");

        Fails("taken", Taken, () => Upload("d", [1]));
        Fails("taken", Taken, () => Upload("D", [1], replace: true));

        Assert.Equal(["CLAUDE.md", "d", "d/x.txt", "main.tex"], Paths());
        Assert.Empty(_store.Deleted(_project));
    }

    [Fact]
    public void Path_through_a_file_is_taken_also_with_replace()
    {
        Upload("a", [1]);

        Fails("taken", Taken, () => Upload("a/b.png", [1], replace: true));
    }

    // Replacing

    [Fact]
    public void Replace_deletes_the_old_file_restorably_and_creates_a_new_item()
    {
        var old = Upload("a.png", [1]);

        var item = Upload("a.png", [2, 3], replace: true);

        Assert.NotEqual(old.Id, item.Id);
        Assert.Equal([2, 3], _store.ReadBytes(item.Id));
        Assert.Equal(old.Id, Assert.Single(_store.Deleted(_project)).Id);
        var restored = _store.Restore(old.Id);
        Assert.Equal("a (restored).png", restored.Path);
        Assert.Equal([1], _store.ReadBytes(old.Id));
    }

    [Fact]
    public void Replace_where_nothing_is_just_creates_the_file()
    {
        var item = Upload("a.png", [1], replace: true);

        Assert.Equal("a.png", item.Path);
        Assert.Empty(_store.Deleted(_project));
    }

    [Fact]
    public void Replacing_the_main_file_makes_the_new_one_the_main_file()
    {
        var item = Upload("MAIN.tex", Utf8("new"), replace: true);

        Assert.Equal(item.Id, _store.GetProject(_project).MainFileId);
        Assert.Equal("MAIN.tex", item.Path);
    }

    [Fact]
    public void Replacing_another_file_leaves_the_main_file()
    {
        var main = _store.GetProject(_project).MainFileId;

        Upload("CLAUDE.md", Utf8("new"), replace: true);

        Assert.Equal(main, _store.GetProject(_project).MainFileId);
    }

    [Fact]
    public void Replace_works_in_a_project_that_holds_2000_items()
    {
        for (var i = 2; i < 2000; i++)
        {
            _store.CreateText(_project, $"f{i}.txt", "");
        }

        Upload("f2.txt", Utf8("new"), replace: true);
        Fails("too_large", "A project can hold at most 2,000 files and folders.", () => Upload("x.png", [1]));

        Assert.Equal(2000, _store.Items(_project).Count);
    }

    [Fact]
    public void Each_upload_raises_TreeChanged_once_and_a_refused_one_not_at_all()
    {
        var changed = new List<string>();
        _store.TreeChanged += changed.Add;

        Upload("a.png", [1]);
        Upload("a.png", [2], replace: true);
        _store.CreateBinary(_project, "b.png", [1]);
        Assert.Throws<StoreException>(() => Upload("a.png", [3]));

        Assert.Equal([_project, _project, _project], changed);
    }

    // Limits

    [Fact]
    public void File_of_20_MB_is_allowed_and_one_byte_more_is_too_large()
    {
        var data = new byte[ProjectStore.MaxFileBytes + 1];

        Fails("too_large", FileTooLarge, () => Upload("a.bin", data));
        Fails("too_large", FileTooLarge, () => _store.CreateBinary(_project, "a.bin", data));
        Assert.Equal(["CLAUDE.md", "main.tex"], Paths());

        Assert.Equal(ProjectStore.MaxFileBytes, Upload("a.bin", data[1..]).Size);
    }

    [Fact]
    public void Project_holds_300_MB_and_not_one_byte_more()
    {
        LeaveRoom(10);

        Fails("too_large", ProjectTooLarge, () => Upload("new/a.bin", new byte[11]));
        Fails("too_large", ProjectTooLarge, () => Upload("new/a.txt", Utf8(new string('a', 11))));
        Fails("too_large", ProjectTooLarge, () => _store.CreateBinary(_project, "new/a.bin", new byte[11]));
        Assert.Equal(["CLAUDE.md", "main.tex"], Paths());

        Upload("a.bin", new byte[10]);
    }

    [Fact]
    public void Deleted_files_count_for_the_project_size()
    {
        var item = Upload("a.bin", new byte[10]);
        _store.Delete(item.Id);
        LeaveRoom(5);

        Fails("too_large", ProjectTooLarge, () => Upload("b.bin", new byte[6]));
    }

    [Fact]
    public void New_text_may_fill_the_project_to_300_MB_and_not_one_byte_more()
    {
        LeaveRoom(10);

        Fails("too_large", ProjectTooLarge, () => _store.CreateText(_project, "new/a.txt", new string('a', 11)));
        Fails("too_large", ProjectTooLarge, () => _store.CreateText(_project, "new/a.txt", "ğğğğğğ")); // 12 bytes
        Assert.Equal(["CLAUDE.md", "main.tex"], Paths());

        _store.CreateText(_project, "a.txt", new string('a', 10));
    }

    [Fact]
    public void New_text_counts_deleted_files_for_the_project_size()
    {
        var item = Upload("a.bin", new byte[10]);
        _store.Delete(item.Id);
        LeaveRoom(5);

        Fails("too_large", ProjectTooLarge, () => _store.CreateText(_project, "b.txt", "abcdef"));
    }

    [Fact]
    public void Replace_that_passes_the_project_limit_keeps_the_old_file()
    {
        var old = Upload("a.bin", new byte[10]);
        LeaveRoom(5);

        Fails("too_large", ProjectTooLarge, () => Upload("a.bin", new byte[6], replace: true));

        Assert.Equal(old, _store.Find(_project, "a.bin"));
        Assert.Empty(_store.Deleted(_project));
    }

    // Two at once

    private static async Task<string[]> Together(Action first, Action second)
    {
        using var together = new Barrier(2);

        string Run(Action action)
        {
            together.SignalAndWait(TimeSpan.FromSeconds(10));
            try
            {
                action();
                return "ok";
            }
            catch (StoreException error)
            {
                return error.Code;
            }
        }

        var results = await Task.WhenAll(Task.Run(() => Run(first)), Task.Run(() => Run(second)));
        return results.Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public async Task Two_uploads_to_one_new_path_give_one_item_and_one_taken()
    {
        for (var round = 0; round < 20; round++)
        {
            var path = $"same{round}.png";

            var results = await Together(() => Upload(path, [1]), () => Upload(path, [2]));

            Assert.Equal(["ok", "taken"], results);
        }
    }

    [Fact]
    public async Task Two_uploads_at_once_cannot_pass_the_project_limit_together()
    {
        for (var round = 0; round < 20; round++)
        {
            LeaveRoom(10);

            var results = await Together(
                () => Upload($"a{round}.bin", new byte[6]), () => Upload($"b{round}.bin", new byte[6]));

            Assert.Equal(["ok", "too_large"], results);
        }
    }
}
