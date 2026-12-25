using Microsoft.Extensions.Time.Testing;

namespace Ltx.Tests;

/// <summary>Projects, folders and text files in the database.</summary>
public sealed class ProjectStoreTests : IDisposable
{
    private const string Taken = "This name is already used.";
    private const string NotFound = "Not found. It may have been deleted.";
    private const string BadRequest = "The request could not be read.";
    private const string TooMany = "A project can hold at most 2,000 files and folders.";

    private const string MainTex = """
        \documentclass{article}
        \usepackage{amsmath,graphicx,hyperref}
        \title{New document}
        \author{}
        \begin{document}
        \maketitle
        \section{Introduction}
        Start writing here.
        \end{document}
        """;

    private const string ClaudeMd = """
        # Rules of this project
        - The PDF is built with Tectonic (XeTeX). Turkish letters can be typed directly.
        - Write one sentence per line, so that two people rarely change the same line.
        - Change only what was asked for. Build the PDF after a change and fix new errors.
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("ltx-store-").FullName;
    private readonly FakeTimeProvider _clock = new();
    private readonly Db _db;
    private readonly ProjectStore _store;

    public ProjectStoreTests()
    {
        _db = new Db(new AppPaths(_folder, "fixed", "dev"));
        _store = new ProjectStore(_db, _clock);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static void Fails(string code, string message, Action action)
    {
        var error = Assert.Throws<StoreException>(action);
        Assert.Equal(code, error.Code);
        Assert.Equal(message, error.Message);
    }

    private string NewProject(string name = "Paper") => _store.CreateProject(name).Id;

    private string ReadText(string itemId) => new LiveDocs(_db, _store, _clock).Read(itemId).Text;

    /// <summary>The paths of a project without the two files every new project has.</summary>
    private IEnumerable<string> Paths(string projectId) =>
        _store.Items(projectId).Select(item => item.Path).Where(path => path is not ("main.tex" or "CLAUDE.md"));

    private Item At(string projectId, string path)
    {
        var item = _store.Find(projectId, path);
        Assert.True(item is not null, $"There is no item at {path}.");
        return item;
    }

    private long Count(string table)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table}";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Fills a new project, which has two files, up to the given number of items.</summary>
    private void Fill(string projectId, int items)
    {
        for (var i = 2; i < items; i++)
        {
            _store.CreateText(projectId, $"f{i}.txt", "");
        }
    }

    // Projects

    [Fact]
    public void There_are_no_projects_at_first()
    {
        Assert.Empty(_store.Projects());
        Assert.Empty(_store.DeletedProjects());
    }

    [Fact]
    public void Created_project_is_listed_and_has_an_id_of_16_hex_digits()
    {
        var project = _store.CreateProject("Paper");

        Assert.Matches("^[0-9a-f]{16}$", project.Id);
        Assert.Equal("Paper", project.Name);
        Assert.Equal(project, Assert.Single(_store.Projects()));
        Assert.Equal(project, _store.GetProject(project.Id));
    }

    [Fact]
    public void New_project_has_main_tex_as_main_file_and_CLAUDE_md()
    {
        var project = _store.CreateProject("Paper");

        var items = _store.Items(project.Id);

        Assert.Equal(2, items.Count);
        var main = At(project.Id, "main.tex");
        var rules = At(project.Id, "CLAUDE.md");
        Assert.Equal(main.Id, project.MainFileId);
        Assert.Equal("text", main.Kind);
        Assert.Equal(project.Id, main.ProjectId);
        Assert.Equal(MainTex, ReadText(main.Id).TrimEnd('\n'));
        Assert.Equal(ClaudeMd, ReadText(rules.Id).TrimEnd('\n'));
    }

    [Theory]
    [InlineData("", "A name cannot be empty.")]
    [InlineData("..", "A name cannot be . or ..")]
    [InlineData("con", "Windows reserves this name.")]
    [InlineData("a:b", "A name cannot contain < > : \" \\ | ? *")]
    public void Project_name_that_is_not_allowed_is_refused(string name, string message)
    {
        Fails("bad_name", message, () => _store.CreateProject(name));

        Assert.Empty(_store.Projects());
    }

    [Fact]
    public void Project_name_with_a_slash_is_refused()
    {
        var error = Assert.Throws<StoreException>(() => _store.CreateProject("a/b"));

        Assert.Equal("bad_name", error.Code);
        Assert.Empty(_store.Projects());
    }

    [Fact]
    public void Two_projects_cannot_differ_only_in_case()
    {
        NewProject("Paper");
        var other = NewProject("Other");

        Fails("taken", Taken, () => _store.CreateProject("PAPER"));
        Fails("taken", Taken, () => _store.RenameProject(other, "paper"));
    }

    [Fact]
    public void Renaming_a_project_changes_its_name_also_only_in_case()
    {
        var id = NewProject("Paper");

        _store.RenameProject(id, "Thesis");
        Assert.Equal("Thesis", _store.GetProject(id).Name);

        _store.RenameProject(id, "THESIS");
        Assert.Equal("THESIS", _store.GetProject(id).Name);
    }

    [Fact]
    public void Deleted_project_is_listed_as_deleted_with_its_time()
    {
        var id = NewProject("Paper");
        _clock.Advance(TimeSpan.FromMinutes(5));

        _store.DeleteProject(id);

        Assert.Empty(_store.Projects());
        Assert.Equal(
            new DeletedProject(id, "Paper", _clock.GetUtcNow().ToUnixTimeMilliseconds()),
            Assert.Single(_store.DeletedProjects()));
    }

    [Fact]
    public void Restored_project_has_its_items_but_not_those_deleted_before()
    {
        var id = NewProject();
        _store.CreateText(id, "keep.txt", "k");
        _store.Delete(_store.CreateText(id, "gone.txt", "g").Id);
        _store.DeleteProject(id);

        var restored = _store.RestoreProject(id);

        Assert.Equal("Paper", restored.Name);
        Assert.NotNull(restored.MainFileId);
        Assert.Equal(["keep.txt"], Paths(id));
        Assert.Empty(_store.DeletedProjects());
    }

    [Fact]
    public void Restored_project_whose_name_is_taken_gets_a_suffix()
    {
        var first = NewProject("Paper");
        _store.DeleteProject(first);
        var second = NewProject("Paper");
        _store.DeleteProject(second);
        NewProject("Paper");

        Assert.Equal("Paper (restored)", _store.RestoreProject(first).Name);
        Assert.Equal("Paper (restored 2)", _store.RestoreProject(second).Name);
    }

    [Fact]
    public void Items_of_a_deleted_project_are_not_found_everywhere()
    {
        var id = NewProject();
        var main = At(id, "main.tex");
        var deleted = _store.CreateText(id, "old.txt", "");
        _store.Delete(deleted.Id);
        _store.DeleteProject(id);

        Fails("not_found", NotFound, () => _store.GetProject(id));
        Fails("not_found", NotFound, () => _store.Items(id));
        Fails("not_found", NotFound, () => _store.Deleted(id));
        Fails("not_found", NotFound, () => _store.Get(main.Id));
        Fails("not_found", NotFound, () => ReadText(main.Id));
        Fails("not_found", NotFound, () => _store.CreateText(id, "a.txt", ""));
        Fails("not_found", NotFound, () => _store.CreateFolder(id, "d"));
        Fails("not_found", NotFound, () => _store.Move(main.Id, "b.tex"));
        Fails("not_found", NotFound, () => _store.Delete(main.Id));
        Fails("not_found", NotFound, () => _store.Restore(deleted.Id));
        Fails("not_found", NotFound, () => _store.SetMainFile(id, main.Id));
        Fails("not_found", NotFound, () => _store.RenameProject(id, "New"));
        Assert.Null(_store.Find(id, "main.tex"));
    }

    [Fact]
    public void Unknown_ids_are_not_found()
    {
        const string Unknown = "0000000000000000";

        Fails("not_found", NotFound, () => _store.GetProject(Unknown));
        Fails("not_found", NotFound, () => _store.DeleteProject(Unknown));
        Fails("not_found", NotFound, () => _store.RestoreProject(Unknown));
        Fails("not_found", NotFound, () => _store.Items(Unknown));
        Fails("not_found", NotFound, () => _store.Get(Unknown));
        Fails("not_found", NotFound, () => _store.Move(Unknown, "a"));
        Fails("not_found", NotFound, () => _store.Delete(Unknown));
        Fails("not_found", NotFound, () => _store.Restore(Unknown));
        Fails("not_found", NotFound, () => ReadText(Unknown));
    }

    [Fact]
    public void Deleting_or_restoring_a_project_twice_is_not_found()
    {
        var id = NewProject();

        _store.DeleteProject(id);
        Fails("not_found", NotFound, () => _store.DeleteProject(id));

        _store.RestoreProject(id);
        Fails("not_found", NotFound, () => _store.RestoreProject(id));
    }

    // Creating

    [Fact]
    public void Created_text_file_is_found_and_read()
    {
        var id = NewProject();

        var item = _store.CreateText(id, "notes.tex", "hello\n");

        Assert.Matches("^[0-9a-f]{16}$", item.Id);
        Assert.Equal(new Item(item.Id, id, "notes.tex", "text", 6), item);
        Assert.Equal(item, _store.Get(item.Id));
        Assert.Equal(item, _store.Find(id, "NOTES.TEX"));
        Assert.Equal("hello\n", ReadText(item.Id));
    }

    [Fact]
    public void Size_is_the_number_of_UTF_8_bytes_and_a_folder_has_none()
    {
        var id = NewProject();

        Assert.Equal(2, _store.CreateText(id, "a.txt", "ğ").Size);
        Assert.Equal(0, _store.CreateFolder(id, "d").Size);
    }

    [Fact]
    public void Text_is_stored_as_snapshot_version_0()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "a.txt", "abc");

        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT version || ':' || text FROM snapshots WHERE item_id = $id";
        command.Parameters.AddWithValue("$id", item.Id);

        Assert.Equal("0:abc", command.ExecuteScalar());
    }

    [Fact]
    public void Line_endings_are_stored_as_line_feed_only()
    {
        var id = NewProject();

        var item = _store.CreateText(id, "a.txt", "a\r\nb\rc\nd\r\n");

        Assert.Equal("a\nb\nc\nd\n", ReadText(item.Id));
    }

    [Fact]
    public void Text_with_a_NUL_or_a_lone_surrogate_is_refused_and_no_folder_stays()
    {
        var id = NewProject();

        Fails("bad_request", BadRequest, () => _store.CreateText(id, "new/a.txt", "a\0b"));
        Fails("bad_request", BadRequest, () => _store.CreateText(id, "new/a.txt", "a\uD800b"));
        Fails("bad_request", BadRequest, () => _store.CreateText(id, "new/a.txt", "a\uDC00"));

        Assert.Empty(Paths(id));
    }

    [Fact]
    public void Text_of_2000000_characters_is_allowed_and_one_more_is_too_large()
    {
        var id = NewProject();
        var longest = new string('a', 2_000_000);

        Assert.Equal(2_000_000, _store.CreateText(id, "a.txt", longest).Size);
        Fails("too_large", "A text can have at most 2,000,000 characters.",
            () => _store.CreateText(id, "b.txt", longest + "a"));
        Assert.Equal(["a.txt"], Paths(id));
    }

    [Fact]
    public void Missing_folders_are_created_with_the_file()
    {
        var id = NewProject();

        _store.CreateText(id, "a/b/c.tex", "");

        Assert.Equal(["a", "a/b", "a/b/c.tex"], Paths(id));
        Assert.Equal("folder", At(id, "a").Kind);
        Assert.Equal("folder", At(id, "a/b").Kind);
    }

    [Fact]
    public void Existing_folder_keeps_its_spelling()
    {
        var id = NewProject();
        _store.CreateFolder(id, "Images");

        var item = _store.CreateText(id, "images/a.tex", "");

        Assert.Equal("Images/a.tex", item.Path);
        Assert.Equal(["Images", "Images/a.tex"], Paths(id));
    }

    [Fact]
    public void Path_through_a_file_is_taken()
    {
        var id = NewProject();
        _store.CreateText(id, "a", "");

        Fails("taken", Taken, () => _store.CreateText(id, "a/b.tex", ""));
        Fails("taken", Taken, () => _store.CreateFolder(id, "a/b"));

        Assert.Equal(["a"], Paths(id));
    }

    [Fact]
    public void Two_living_items_cannot_differ_only_in_case()
    {
        var id = NewProject();
        _store.CreateText(id, "notes.txt", "");

        Fails("taken", Taken, () => _store.CreateText(id, "Notes.TXT", ""));
        Fails("taken", Taken, () => _store.CreateFolder(id, "NOTES.txt"));
    }

    [Fact]
    public void Bad_path_is_refused_when_creating_and_moving()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "a.txt", "");
        const string Dots = "A name cannot be . or ..";

        Fails("bad_name", Dots, () => _store.CreateText(id, "../x", ""));
        Fails("bad_name", Dots, () => _store.CreateFolder(id, ".."));
        Fails("bad_name", Dots, () => _store.Move(item.Id, "../x"));
        Assert.Equal(["a.txt"], Paths(id));
    }

    [Fact]
    public void Project_holds_2000_items_and_not_one_more()
    {
        var id = NewProject();
        Fill(id, 1999);

        Fails("too_large", TooMany, () => _store.CreateText(id, "new/x.txt", ""));
        Assert.Null(_store.Find(id, "new"));

        var last = _store.CreateText(id, "last.txt", "");
        Fails("too_large", TooMany, () => _store.CreateText(id, "over.txt", ""));
        Fails("too_large", TooMany, () => _store.CreateFolder(id, "over"));

        _store.Delete(last.Id);
        _store.CreateText(id, "again.txt", "");
        Fails("too_large", TooMany, () => _store.Restore(last.Id));
        Assert.Equal(2000, _store.Items(id).Count);
    }

    [Fact]
    public async Task Two_people_creating_the_same_path_at_once_get_one_file_and_one_taken()
    {
        var id = NewProject();

        for (var round = 0; round < 20; round++)
        {
            using var together = new Barrier(2);
            var path = $"same{round}.txt";

            string Create()
            {
                together.SignalAndWait(TimeSpan.FromSeconds(10));
                try
                {
                    _store.CreateText(id, path, "");
                    return "created";
                }
                catch (StoreException error)
                {
                    return error.Code;
                }
            }

            var results = await Task.WhenAll(Task.Run(Create), Task.Run(Create));

            Assert.Equal(["created", "taken"], results.Order(StringComparer.Ordinal));
        }
    }

    // Moving

    [Fact]
    public void Moving_a_file_keeps_its_id_and_text_and_creates_folders()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "a.txt", "abc");

        var moved = _store.Move(item.Id, "x/y/b.txt");

        Assert.Equal(item with { Path = "x/y/b.txt" }, moved);
        Assert.Equal("abc", ReadText(item.Id));
        Assert.Equal(["x", "x/y", "x/y/b.txt"], Paths(id));
    }

    [Fact]
    public void Moving_a_folder_moves_everything_in_it()
    {
        var id = NewProject();
        _store.CreateText(id, "a/b/c.tex", "");
        _store.CreateText(id, "ab.tex", "");

        var moved = _store.Move(At(id, "a").Id, "z");

        Assert.Equal("z", moved.Path);
        Assert.Equal(["ab.tex", "z", "z/b", "z/b/c.tex"], Paths(id));
    }

    [Fact]
    public void Moving_a_folder_into_itself_or_below_is_refused()
    {
        var id = NewProject();
        _store.CreateText(id, "a/b/c.tex", "");
        var folder = At(id, "a");

        Fails("bad_request", BadRequest, () => _store.Move(folder.Id, "a/a"));
        Fails("bad_request", BadRequest, () => _store.Move(folder.Id, "A/b/d"));

        Assert.Equal(["a", "a/b", "a/b/c.tex"], Paths(id));
    }

    [Fact]
    public void Changing_only_the_case_is_allowed()
    {
        var id = NewProject();
        _store.CreateText(id, "dir/a.tex", "");

        _store.Move(At(id, "dir").Id, "Dir");
        _store.Move(At(id, "dir/a.tex").Id, "Dir/A.tex");

        Assert.Equal(["Dir", "Dir/A.tex"], Paths(id));
    }

    [Fact]
    public void Move_never_overwrites()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "a.txt", "a");
        var other = _store.CreateText(id, "b.txt", "b");
        _store.CreateFolder(id, "d");

        Fails("taken", Taken, () => _store.Move(item.Id, "B.txt"));
        Fails("taken", Taken, () => _store.Move(item.Id, "d"));
        Fails("taken", Taken, () => _store.Move(item.Id, "b.txt/c.txt"));

        Assert.Equal("a.txt", _store.Get(item.Id).Path);
        Assert.Equal("b", ReadText(other.Id));
    }

    [Fact]
    public void Moving_a_folder_cannot_push_a_child_over_200_characters()
    {
        var id = NewProject();
        var child = new string('c', 100);
        _store.CreateText(id, $"a/{child}", "");

        Fails("bad_name", "A path can have at most 200 characters.",
            () => _store.Move(At(id, "a").Id, new string('b', 100)));

        Assert.Equal(["a", $"a/{child}"], Paths(id));
    }

    [Fact]
    public void Moving_a_folder_cannot_push_a_child_over_10_parts()
    {
        var id = NewProject();
        _store.CreateText(id, "a/2/3/4/5/6/7/8/9/f", "");

        Fails("bad_name", "A path can have at most 10 parts.", () => _store.Move(At(id, "a").Id, "x/a"));

        Assert.NotNull(_store.Find(id, "a/2/3/4/5/6/7/8/9/f"));
        Assert.Null(_store.Find(id, "x"));
    }

    // Deleting and restoring

    [Fact]
    public void Deleting_a_folder_hides_everything_in_it_and_lists_only_the_folder()
    {
        var id = NewProject();
        var file = _store.CreateText(id, "a/b/c.tex", "");
        var folder = At(id, "a");
        _clock.Advance(TimeSpan.FromMinutes(5));

        _store.Delete(folder.Id);

        Assert.Empty(Paths(id));
        Assert.Null(_store.Find(id, "a/b/c.tex"));
        Fails("not_found", NotFound, () => _store.Get(file.Id));
        Fails("not_found", NotFound, () => ReadText(file.Id));
        Assert.Equal(
            new DeletedItem(folder.Id, "a", "folder", _clock.GetUtcNow().ToUnixTimeMilliseconds()),
            Assert.Single(_store.Deleted(id)));
    }

    [Fact]
    public void Delete_removes_no_rows()
    {
        var id = NewProject();
        _store.CreateText(id, "a/b.tex", "x");
        var items = Count("items");
        var snapshots = Count("snapshots");

        _store.Delete(At(id, "a").Id);
        _store.DeleteProject(id);

        Assert.Equal(items, Count("items"));
        Assert.Equal(snapshots, Count("snapshots"));
        Assert.Equal(1, Count("projects"));
    }

    [Fact]
    public void Restore_brings_back_exactly_what_was_deleted_together()
    {
        var id = NewProject();
        _store.CreateText(id, "a/keep.tex", "k");
        _store.Delete(_store.CreateText(id, "a/earlier.tex", "").Id);
        var folder = At(id, "a");
        _store.Delete(folder.Id);

        var restored = _store.Restore(folder.Id);

        Assert.Equal("a", restored.Path);
        Assert.Equal(["a", "a/keep.tex"], Paths(id));
        Assert.Equal("k", ReadText(At(id, "a/keep.tex").Id));
        Assert.Equal("a/earlier.tex", Assert.Single(_store.Deleted(id)).Path);
    }

    [Fact]
    public void Restore_creates_missing_parent_folders()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "a/b/c.tex", "");
        _store.Delete(item.Id);
        _store.Delete(At(id, "a").Id);

        _store.Restore(item.Id);

        Assert.Equal(["a", "a/b", "a/b/c.tex"], Paths(id));
    }

    [Theory]
    [InlineData("notes.tex", "notes (restored).tex", "notes (restored 2).tex")]
    [InlineData("a.tar.gz", "a.tar (restored).gz", "a.tar (restored 2).gz")]
    [InlineData("README", "README (restored)", "README (restored 2)")]
    [InlineData(".latexmkrc", ".latexmkrc (restored)", ".latexmkrc (restored 2)")]
    public void Restored_file_whose_path_is_taken_gets_a_suffix(string path, string first, string second)
    {
        var id = NewProject();
        var one = _store.CreateText(id, path, "1");
        _store.Delete(one.Id);
        var two = _store.CreateText(id, path, "2");
        _store.Delete(two.Id);
        _store.CreateText(id, path, "3");

        Assert.Equal(first, _store.Restore(one.Id).Path);
        Assert.Equal(second, _store.Restore(two.Id).Path);
    }

    [Fact]
    public void Restored_folder_whose_path_is_taken_gets_a_suffix_and_takes_its_files_along()
    {
        var id = NewProject();
        _store.CreateText(id, "v1.2/a.tex", "");
        var folder = At(id, "v1.2");
        _store.Delete(folder.Id);
        _store.CreateFolder(id, "v1.2");

        var restored = _store.Restore(folder.Id);

        Assert.Equal("v1.2 (restored)", restored.Path);
        Assert.NotNull(_store.Find(id, "v1.2 (restored)/a.tex"));
    }

    [Fact]
    public void Restore_below_what_is_now_a_file_is_taken()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "a/b.tex", "");
        _store.Delete(item.Id);
        _store.Delete(At(id, "a").Id);
        _store.CreateText(id, "a", "");

        Fails("taken", Taken, () => _store.Restore(item.Id));

        Assert.Equal(["a"], Paths(id));
    }

    [Fact]
    public void Item_deleted_along_with_its_folder_cannot_be_restored_alone()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "a/b.tex", "");
        _store.Delete(At(id, "a").Id);

        Fails("not_found", NotFound, () => _store.Restore(item.Id));
    }

    [Fact]
    public void Deleting_or_restoring_an_item_twice_is_not_found()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "a.txt", "");

        _store.Delete(item.Id);
        Fails("not_found", NotFound, () => _store.Delete(item.Id));

        _store.Restore(item.Id);
        Fails("not_found", NotFound, () => _store.Restore(item.Id));
    }

    // Main file

    [Fact]
    public void Another_tex_file_in_the_top_folder_can_be_the_main_file()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "thesis.TEX", "");

        _store.SetMainFile(id, item.Id);

        Assert.Equal(item.Id, _store.GetProject(id).MainFileId);
        Assert.Equal(item.Id, Assert.Single(_store.Projects()).MainFileId);
    }

    [Fact]
    public void Main_file_must_be_a_tex_text_file_in_the_top_folder()
    {
        var id = NewProject();
        var main = _store.GetProject(id).MainFileId;
        var text = _store.CreateText(id, "a.txt", "");
        var below = _store.CreateText(id, "d/a.tex", "");
        var folder = _store.CreateFolder(id, "f.tex");
        var deleted = _store.CreateText(id, "old.tex", "");
        _store.Delete(deleted.Id);

        Fails("bad_request", BadRequest, () => _store.SetMainFile(id, text.Id));
        Fails("bad_request", BadRequest, () => _store.SetMainFile(id, below.Id));
        Fails("bad_request", BadRequest, () => _store.SetMainFile(id, folder.Id));
        Fails("not_found", NotFound, () => _store.SetMainFile(id, deleted.Id));

        Assert.Equal(main, _store.GetProject(id).MainFileId);
    }

    [Fact]
    public void Item_of_another_project_cannot_be_the_main_file()
    {
        var id = NewProject("One");
        var other = _store.CreateProject("Two");

        Fails("not_found", NotFound, () => _store.SetMainFile(id, other.MainFileId!));
    }

    [Fact]
    public void Deleted_main_file_is_returned_as_null_until_it_is_restored()
    {
        var id = NewProject();
        var main = _store.GetProject(id).MainFileId!;

        _store.Delete(main);
        Assert.Null(_store.GetProject(id).MainFileId);
        Assert.Null(Assert.Single(_store.Projects()).MainFileId);

        _store.Restore(main);
        Assert.Equal(main, _store.GetProject(id).MainFileId);
    }

    [Fact]
    public void Main_file_moved_out_of_the_top_folder_is_returned_as_null()
    {
        var id = NewProject();
        var main = _store.GetProject(id).MainFileId!;

        _store.Move(main, "d/main.tex");
        Assert.Null(_store.GetProject(id).MainFileId);

        _store.Move(main, "paper.tex");
        Assert.Equal(main, _store.GetProject(id).MainFileId);
    }

    // Reading, events, restarts

    [Fact]
    public void Items_are_sorted_by_path()
    {
        var id = NewProject();
        _store.CreateText(id, "c.txt", "");
        _store.CreateText(id, "b/z.txt", "");
        _store.CreateText(id, "a.txt", "");
        _store.CreateText(id, "b/a.txt", "");

        Assert.Equal(["a.txt", "b", "b/a.txt", "b/z.txt", "c.txt"], Paths(id));
    }

    [Fact]
    public void Folder_has_no_text()
    {
        var id = NewProject();
        var folder = _store.CreateFolder(id, "d");

        Fails("bad_request", BadRequest, () => ReadText(folder.Id));
    }

    [Fact]
    public void Every_change_raises_TreeChanged_once_after_it_is_stored()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "a.tex", "");
        var seen = new List<string>();
        _store.TreeChanged += projectId =>
        {
            using var connection = _db.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT group_concat(path || ':' || (deleted_at IS NULL), ',') FROM items";
            command.ExecuteScalar();
            seen.Add(projectId);
        };

        void Once(string change, Action action)
        {
            seen.Clear();
            action();
            Assert.True(seen.SequenceEqual([id]), $"{change} must raise TreeChanged once with the project id.");
        }

        Once("CreateFolder", () => _store.CreateFolder(id, "d"));
        Once("CreateText", () => _store.CreateText(id, "e/f.txt", ""));
        Once("Move", () => _store.Move(item.Id, "b.tex"));
        Once("SetMainFile", () => _store.SetMainFile(id, item.Id));
        Once("Delete", () => _store.Delete(item.Id));
        Once("Restore", () => _store.Restore(item.Id));
        Once("RenameProject", () => _store.RenameProject(id, "New"));
        Once("DeleteProject", () => _store.DeleteProject(id));
        Once("RestoreProject", () => _store.RestoreProject(id));
    }

    [Fact]
    public void TreeChanged_handler_already_sees_the_change()
    {
        var id = NewProject();
        var found = false;
        _store.TreeChanged += projectId => found = _store.Find(projectId, "new.txt") is not null;

        _store.CreateText(id, "new.txt", "");

        Assert.True(found, "TreeChanged must be raised after the commit.");
    }

    [Fact]
    public void Refused_change_raises_nothing()
    {
        var id = NewProject();
        var raised = false;
        _store.TreeChanged += _ => raised = true;

        Assert.Throws<StoreException>(() => _store.CreateText(id, "main.tex", ""));

        Assert.False(raised);
    }

    // Restoring under a new name that would be too long

    /// <summary>Deletes the item, puts a new one at its place and restores it.</summary>
    private Item RestoreBesideItsCopy(string projectId, Item item)
    {
        _store.Delete(item.Id);
        if (item.Kind == "folder")
        {
            _store.CreateFolder(projectId, item.Path);
        }
        else
        {
            _store.CreateText(projectId, item.Path, "new");
        }

        return _store.Restore(item.Id);
    }

    [Fact]
    public void Restored_file_with_a_name_of_100_characters_is_shortened_before_the_ending()
    {
        var id = NewProject();
        var item = _store.CreateText(id, new string('a', 96) + ".tex", "old");

        var restored = RestoreBesideItsCopy(id, item);

        Assert.Equal(new string('a', 85) + " (restored).tex", restored.Path);
        Assert.Equal("old", ReadText(restored.Id));
    }

    [Fact]
    public void Restored_file_is_shortened_so_that_its_path_keeps_200_characters()
    {
        var id = NewProject();
        var folder = new string('p', 100) + "/";
        var item = _store.CreateText(id, folder + new string('b', 95) + ".tex", "");

        var restored = RestoreBesideItsCopy(id, item);

        Assert.Equal(folder + new string('b', 84) + " (restored).tex", restored.Path);
    }

    [Fact]
    public void Shortening_a_name_never_cuts_a_character_in_two()
    {
        var id = NewProject();
        var item = _store.CreateText(id, new string('a', 84) + string.Concat(Enumerable.Repeat("😀", 6)) + ".tex", "");

        var restored = RestoreBesideItsCopy(id, item);

        Assert.Equal(new string('a', 84) + " (restored).tex", restored.Path);
    }

    [Fact]
    public void Restored_folder_with_a_long_name_is_shortened()
    {
        var id = NewProject();
        var item = _store.CreateFolder(id, new string('d', 100));

        var restored = RestoreBesideItsCopy(id, item);

        Assert.Equal(new string('d', 89) + " (restored)", restored.Path);
    }

    [Fact]
    public void Restored_folder_is_shortened_so_that_the_files_in_it_still_fit()
    {
        var id = NewProject();
        var folder = _store.CreateFolder(id, new string('f', 50));
        var rest = "/" + new string('g', 100) + "/" + new string('h', 48);
        var file = _store.CreateText(id, folder.Path + rest, "");

        var restored = RestoreBesideItsCopy(id, folder);

        Assert.Equal(new string('f', 39) + " (restored)", restored.Path);
        Assert.Equal(restored.Path + rest, _store.Get(file.Id).Path);
    }

    [Fact]
    public void Restored_project_with_a_name_of_100_characters_is_shortened()
    {
        var name = new string('p', 100);
        var id = NewProject(name);
        _store.DeleteProject(id);
        NewProject(name);

        var restored = _store.RestoreProject(id);

        Assert.Equal(new string('p', 89) + " (restored)", restored.Name);
    }

    [Fact]
    public void Everything_is_still_there_after_a_restart()
    {
        var id = NewProject();
        var item = _store.CreateText(id, "a/b.tex", "abc");

        var after = new ProjectStore(new Db(new AppPaths(_folder, "fixed", "dev")), _clock);

        Assert.Equal("Paper", after.GetProject(id).Name);
        Assert.Equal(item, after.Get(item.Id));
        var docs = new LiveDocs(new Db(new AppPaths(_folder, "fixed", "dev")), after, _clock);
        Assert.Equal("abc", docs.Read(item.Id).Text);
    }
}
