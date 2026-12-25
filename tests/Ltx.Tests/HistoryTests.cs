using Microsoft.Extensions.Time.Testing;

namespace Ltx.Tests;

/// <summary>Who changed what and when, and the text as it was.</summary>
public sealed class HistoryTests : IDisposable
{
    private const string NotFound = "Not found. It may have been deleted.";
    private const string BadRequest = "The request could not be read.";

    private readonly string _folder = Directory.CreateTempSubdirectory("ltx-history-").FullName;
    private readonly FakeTimeProvider _clock = new();
    private readonly ProjectStore _store;
    private readonly LiveDocs _docs;
    private readonly History _history;
    private readonly string _project;
    private readonly string _file;

    public HistoryTests()
    {
        var db = new Db(new AppPaths(_folder, "fixed", "dev"));
        _store = new ProjectStore(db, _clock);
        _docs = new LiveDocs(db, _store, _clock);
        _history = new History(db, _store);
        _project = _store.CreateProject("Paper").Id;
        _file = _store.CreateText(_project, "a.tex", "abc").Id;
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private long Now() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Stores one "x" at the end per update, in pushes of at most 500.</summary>
    private void Type(int count, string author = "Ayşe")
    {
        while (count > 0)
        {
            var state = _docs.Read(_file);
            var batch = Math.Min(count, 500);
            var updates = Enumerable.Range(0, batch)
                .Select(i => new Update("c1", author, $"[{state.Text.Length + i},[0,\"x\"]]"))
                .ToList();
            Assert.Equal(PushResult.Accepted, _docs.Push(_file, state.Version, updates));
            count -= batch;
        }
    }

    private void Claude(string author = "Claude of Ayşe") =>
        _docs.Edit(_file, author, text => new TextEdit(text.Length, 0, "!"));

    private static void Refused(string code, string message, Action action)
    {
        var error = Assert.Throws<StoreException>(action);
        Assert.Equal(code, error.Code);
        Assert.Equal(message, error.Message);
    }

    [Fact]
    public void File_without_changes_has_no_stored_revision() =>
        Assert.Empty(_history.List(_file, null, 50));

    [Fact]
    public void Revision_tells_who_what_and_when()
    {
        var started = Now();
        Type(1);
        _clock.Advance(TimeSpan.FromSeconds(30));
        Type(2);

        var revision = Assert.Single(_history.List(_file, null, 50));

        Assert.Equal("Ayşe", revision.Author);
        Assert.Equal("person", revision.Source);
        Assert.Equal((0L, 3L), (revision.FromVersion, revision.ToVersion));
        Assert.Equal((started, Now()), (revision.StartedAt, revision.EndedAt));
    }

    [Fact]
    public void Revisions_come_newest_first_and_those_of_Claude_are_marked()
    {
        Type(1);
        Claude();
        Type(1, "Ali");

        var list = _history.List(_file, null, 50);

        Assert.Equal(
            [("Ali", "person", 2L), ("Claude of Ayşe", "claude", 1L), ("Ayşe", "person", 0L)],
            list.Select(one => (one.Author, one.Source, one.FromVersion)));
        Assert.True(list[0].Id > list[1].Id && list[1].Id > list[2].Id, "Ids must fall from newest to oldest.");
    }

    [Fact]
    public void List_gives_at_most_count_and_goes_on_before_a_revision()
    {
        for (var i = 0; i < 7; i++)
        {
            Claude();
        }

        var first = _history.List(_file, null, 3);
        var second = _history.List(_file, first[^1].Id, 3);
        var third = _history.List(_file, second[^1].Id, 3);

        Assert.Equal([6L, 5, 4], first.Select(one => one.FromVersion));
        Assert.Equal([3L, 2, 1], second.Select(one => one.FromVersion));
        Assert.Equal([0L], third.Select(one => one.FromVersion));
        Assert.Empty(_history.List(_file, third[^1].Id, 3));
    }

    [Fact]
    public void List_holds_only_the_revisions_of_this_file()
    {
        var other = _store.CreateText(_project, "b.tex", "").Id;
        _docs.Edit(other, "Claude of Ali", _ => new TextEdit(0, 0, "other"));
        Claude();

        Assert.Equal("Claude of Ayşe", Assert.Single(_history.List(_file, null, 50)).Author);
    }

    [Fact]
    public void History_survives_rename_and_move()
    {
        Type(2);
        var before = _history.List(_file, null, 50);
        _store.CreateFolder(_project, "parts");

        _store.Move(_file, "parts/renamed.tex");

        Assert.Equal(before, _history.List(_file, null, 50));
        Assert.Equal("abc", _history.Since(_file, 0).Text);
    }

    [Fact]
    public void History_survives_delete_and_restore()
    {
        Type(2);
        var before = _history.List(_file, null, 50);

        _store.Delete(_file);
        _store.Restore(_file);

        Assert.Equal(before, _history.List(_file, null, 50));
        Assert.Equal(2, _history.Since(_file, 0).Updates.Count);
    }

    [Fact]
    public void Since_gives_the_text_at_a_version_and_the_updates_after_it()
    {
        Type(1);
        Claude();
        Type(1, "Ali");

        var changes = _history.Since(_file, 1);

        Assert.Equal((1L, "abcx", 3L), (changes.From, changes.Text, changes.Version));
        Assert.Equal(
            [new Update("server", "Claude of Ayşe", "[4,[0,\"!\"]]"), new Update("c1", "Ali", "[5,[0,\"x\"]]")],
            changes.Updates.Select(one => one with { Changes = one.Changes.Replace(" ", "") }));
    }

    [Fact]
    public void Since_zero_of_a_file_without_changes_gives_its_first_text()
    {
        var changes = _history.Since(_file, 0);

        Assert.Equal((0L, "abc", 0L), (changes.From, changes.Text, changes.Version));
        Assert.Empty(changes.Updates);
    }

    [Fact]
    public void Since_the_current_version_gives_the_current_text_and_no_updates()
    {
        Type(3);

        var changes = _history.Since(_file, 3);

        Assert.Equal((3L, "abcxxx", 3L), (changes.From, changes.Text, changes.Version));
        Assert.Empty(changes.Updates);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(499)]
    [InlineData(500)]
    [InlineData(501)]
    [InlineData(1100)]
    [InlineData(1203)]
    public void Since_is_right_on_both_sides_of_a_snapshot(int from)
    {
        Type(1203);

        var changes = _history.Since(_file, from);

        Assert.Equal("abc" + new string('x', from), changes.Text);
        Assert.Equal(1203, changes.Version);
        Assert.Equal(1203 - from, changes.Updates.Count);
        Assert.Equal(_docs.Read(_file).Text, changes.Updates.Aggregate(
            changes.Text, (text, update) => TextChange.Apply(text, update.Changes)));
    }

    [Fact]
    public void Since_gives_all_of_10000_updates()
    {
        Type(10_000);

        var changes = _history.Since(_file, 0);

        Assert.Equal(("abc", 10_000L, 10_000), (changes.Text, changes.Version, changes.Updates.Count));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(long.MaxValue)]
    public void Since_a_version_that_does_not_exist_is_refused(long from)
    {
        Type(2);

        Refused("bad_request", BadRequest, () => _history.Since(_file, from));
    }

    [Fact]
    public void Folder_has_no_history()
    {
        var folder = _store.CreateFolder(_project, "parts").Id;

        Refused("bad_request", BadRequest, () => _history.List(folder, null, 50));
        Refused("bad_request", BadRequest, () => _history.Since(folder, 0));
    }

    [Fact]
    public void Binary_file_has_no_history()
    {
        var binary = _store.CreateBinary(_project, "a.png", [1, 2, 3]).Id;

        Refused("bad_request", BadRequest, () => _history.List(binary, null, 50));
        Refused("bad_request", BadRequest, () => _history.Since(binary, 0));
    }

    [Fact]
    public void Unknown_item_is_not_found()
    {
        Refused("not_found", NotFound, () => _history.List("nothing", null, 50));
        Refused("not_found", NotFound, () => _history.Since("nothing", 0));
    }
}
