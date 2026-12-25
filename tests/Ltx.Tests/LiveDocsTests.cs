using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;

namespace Ltx.Tests;

/// <summary>The texts of the files: versions, stored updates and revisions.</summary>
public sealed class LiveDocsTests : IDisposable
{
    private const string NotFound = "Not found. It may have been deleted.";
    private const string BadRequest = "The request could not be read.";

    private readonly string _folder = Directory.CreateTempSubdirectory("ltx-live-").FullName;
    private readonly FakeTimeProvider _clock = new();
    private readonly Db _db;
    private readonly ProjectStore _store;
    private readonly LiveDocs _docs;
    private readonly string _project;
    private readonly string _file;
    private readonly List<DocChanged> _changed = [];

    public LiveDocsTests()
    {
        _db = new Db(new AppPaths(_folder, "fixed", "dev"));
        _store = new ProjectStore(_db, _clock);
        _project = _store.CreateProject("Paper").Id;
        _file = _store.CreateText(_project, "a.tex", "abc").Id;
        _docs = Restarted();
        _docs.Changed += _changed.Add;
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Another object on the same database, as after a restart or in a second process.</summary>
    private LiveDocs Restarted() => new(_db, _store, _clock);

    private static Update By(string author, string changes, string client = "c1") => new(client, author, changes);

    private long Scalar(string sql)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>One line per row, the columns joined by "|".</summary>
    private List<string> Rows(string sql)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i))));
        }

        return rows;
    }

    private long StoredUpdates() => Scalar($"SELECT count(*) FROM updates WHERE item_id = '{_file}'");

    private List<string> Revisions() => Rows(
        $"SELECT author, source, from_version, to_version FROM revisions WHERE item_id = '{_file}' ORDER BY id");

    private long Now() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private static (DocState State, IReadOnlyList<Update> Updates) Open(LiveDocs docs, string id, long? since)
    {
        (DocState, IReadOnlyList<Update>)? answer = null;
        docs.Open(id, since, (state, updates) => answer = (state, updates));
        Assert.True(answer is not null, "Open must call send before it returns.");
        return answer.Value;
    }

    /// <summary>Puts one character at the end, at whatever version the file has.</summary>
    private static void Append(LiveDocs docs, string id, string text, string author = "Ayşe")
    {
        var state = docs.Read(id);
        var changes = Change.Insert(state.Text.Length, text, state.Text.Length);
        Assert.Equal(PushResult.Accepted, docs.Push(id, state.Version, [By(author, changes)]));
    }

    private static void Fails(string code, string message, Action action)
    {
        var error = Assert.Throws<StoreException>(action);
        Assert.Equal(code, error.Code);
        Assert.Equal(message, error.Message);
    }

    // Reading and opening

    [Fact]
    public void New_file_has_version_0_and_its_text() => Assert.Equal(new DocState(0, "abc"), _docs.Read(_file));

    [Fact]
    public void Empty_file_can_be_read_and_opened()
    {
        var empty = _store.CreateText(_project, "empty.tex", "").Id;

        var (state, updates) = Open(_docs, empty, null);

        Assert.Equal(new DocState(0, ""), state);
        Assert.Empty(updates);
    }

    [Fact]
    public void Read_of_an_unknown_or_deleted_file_is_not_found()
    {
        Fails("not_found", NotFound, () => _docs.Read("0000000000000000"));
        _docs.Read(_file);
        _store.Delete(_file);

        Fails("not_found", NotFound, () => _docs.Read(_file));
        Fails("not_found", NotFound, () => _docs.Open(_file, null, (_, _) => { }));
    }

    [Fact]
    public void Read_of_a_folder_or_binary_file_is_a_bad_request()
    {
        var folder = _store.CreateFolder(_project, "f").Id;
        var binary = _store.CreateBinary(_project, "a.png", [1]).Id;

        Fails("bad_request", BadRequest, () => _docs.Read(folder));
        Fails("bad_request", BadRequest, () => _docs.Read(binary));
    }

    [Fact]
    public void Open_with_an_older_version_gives_the_missing_updates()
    {
        _docs.Push(_file, 0, [By("Ayşe", Change.Insert(3, "d", 3))]);
        _docs.Push(_file, 1, [By("Ali", Change.Insert(4, "e", 4), "c2")]);

        var (state, updates) = Open(_docs, _file, 1);
        var (_, none) = Open(_docs, _file, 2);
        var (fresh, nothing) = Open(_docs, _file, null);

        Assert.Equal(new DocState(2, "abcde"), state);
        Assert.Equal([By("Ali", Change.Insert(4, "e", 4), "c2")], updates);
        Assert.Empty(none);
        Assert.Equal(new DocState(2, "abcde"), fresh);
        Assert.Empty(nothing);
    }

    [Fact]
    public void Open_with_a_version_above_the_current_one_is_a_bad_request() =>
        Fails("bad_request", BadRequest, () => _docs.Open(_file, 1, (_, _) => { }));

    // Pushing

    [Fact]
    public void Push_on_the_current_version_is_stored_and_raises_the_version()
    {
        var changes = Change.Insert(3, "d", 3);

        var result = _docs.Push(_file, 0, [By("Ayşe", changes)]);

        Assert.Equal(PushResult.Accepted, result);
        Assert.Equal(new DocState(1, "abcd"), _docs.Read(_file));
        Assert.Equal(
            [$"1|c1|Ayşe|{Now()}|{changes}"],
            Rows($"SELECT version, client_id, author, at, changes FROM updates WHERE item_id = '{_file}'"));
    }

    [Fact]
    public void Several_updates_of_one_push_are_applied_one_after_the_other()
    {
        var result = _docs.Push(
            _file, 0, [By("Ayşe", Change.Insert(3, "d", 3)), By("Ayşe", Change.Insert(4, "e", 4))]);

        Assert.Equal(PushResult.Accepted, result);
        Assert.Equal(new DocState(2, "abcde"), _docs.Read(_file));
    }

    [Fact]
    public void Changed_tells_the_file_the_version_before_and_the_updates()
    {
        _docs.Push(_file, 0, [By("Ayşe", Change.Insert(3, "d", 3))]);
        Update[] two = [By("Ali", Change.Insert(4, "e", 4), "c2"), By("Ali", Change.Insert(5, "f", 5), "c2")];

        _docs.Push(_file, 1, two);

        Assert.Equal(2, _changed.Count);
        Assert.Equal(_file, _changed[1].ItemId);
        Assert.Equal(1, _changed[1].FromVersion);
        Assert.Equal(two, _changed[1].Updates);
    }

    [Fact]
    public void Changed_is_raised_after_the_commit()
    {
        long stored = -1;
        _docs.Changed += _ => stored = StoredUpdates();

        _docs.Push(_file, 0, [By("Ayşe", Change.Insert(3, "d", 3))]);

        Assert.Equal(1, stored);
    }

    [Fact]
    public void Same_push_twice_is_stale_the_second_time_and_the_text_holds_it_once()
    {
        Update[] push = [By("Ayşe", Change.Insert(3, "d", 3))];
        _docs.Push(_file, 0, push);

        var again = _docs.Push(_file, 0, push);

        Assert.Equal(PushResult.Stale, again);
        Assert.Equal(new DocState(1, "abcd"), _docs.Read(_file));
        Assert.Single(_changed);
    }

    [Fact]
    public void Push_on_a_version_above_the_current_one_is_rejected()
    {
        var result = _docs.Push(_file, 1, [By("Ayşe", Change.Insert(3, "d", 3))]);

        Assert.Equal(PushResult.Rejected, result);
        Assert.Equal(0, StoredUpdates());
    }

    [Fact]
    public void Push_without_updates_is_rejected()
    {
        Assert.Equal(PushResult.Rejected, _docs.Push(_file, 0, []));
        Assert.Empty(_changed);
        Assert.Empty(Revisions());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public void Push_with_no_or_too_many_updates_is_rejected_also_on_an_old_version(int count)
    {
        Append(_docs, _file, "d");
        var updates = Enumerable.Range(0, count).Select(_ => By("Ali", Change.Insert(0, "x", 3))).ToList();

        Assert.Equal(PushResult.Rejected, _docs.Push(_file, 0, updates));
        Assert.Equal(1, StoredUpdates());
    }

    [Theory]
    [InlineData("""[2,[0,"x"]]""")]
    [InlineData("not json")]
    public void One_bad_update_rejects_the_whole_push(string bad)
    {
        var result = _docs.Push(_file, 0, [By("Ayşe", Change.Insert(3, "d", 3)), By("Ayşe", bad)]);

        Assert.Equal(PushResult.Rejected, result);
        Assert.Equal(new DocState(0, "abc"), _docs.Read(_file));
        Assert.Equal(0, StoredUpdates());
        Assert.Empty(Revisions());
        Assert.Empty(_changed);
    }

    [Fact]
    public void Edit_that_splits_a_pair_is_rejected()
    {
        var file = _store.CreateText(_project, "e.tex", "a😀b").Id;

        Assert.Equal(PushResult.Rejected, _docs.Push(file, 0, [By("Ayşe", Change.Insert(2, "x", 4))]));
        Assert.Equal(new DocState(0, "a😀b"), _docs.Read(file));
    }

    [Fact]
    public void Push_takes_500_updates_and_not_one_more()
    {
        Update[] Many(int count) =>
            Enumerable.Range(0, count).Select(i => By("Ayşe", Change.Insert(3 + i, "x", 3 + i))).ToArray();

        Assert.Equal(PushResult.Rejected, _docs.Push(_file, 0, Many(501)));
        Assert.Equal(0, StoredUpdates());
        Assert.Equal(PushResult.Accepted, _docs.Push(_file, 0, Many(500)));
        Assert.Equal(500, _docs.Read(_file).Version);
    }

    [Fact]
    public void Push_to_a_deleted_unknown_file_or_deleted_project_is_closed()
    {
        Update[] push = [By("Ayşe", Change.Insert(3, "d", 3))];
        Assert.Equal(PushResult.Closed, _docs.Push("0000000000000000", 0, push));
        _docs.Read(_file);
        _store.Delete(_file);
        Assert.Equal(PushResult.Closed, _docs.Push(_file, 0, push));
        _store.Restore(_file);
        _store.DeleteProject(_project);

        Assert.Equal(PushResult.Closed, _docs.Push(_file, 0, push));
        Assert.Equal(0, StoredUpdates());
    }

    [Fact]
    public void Restored_file_goes_on_with_its_version_and_text()
    {
        _docs.Push(_file, 0, [By("Ayşe", Change.Insert(3, "d", 3))]);
        _store.Delete(_file);
        _store.Restore(_file);

        Assert.Equal(new DocState(1, "abcd"), _docs.Read(_file));
        Append(_docs, _file, "e");
        Assert.Equal(new DocState(2, "abcde"), Restarted().Read(_file));
    }

    // Loading and snapshots

    [Fact]
    public void Confirmed_text_survives_a_restart()
    {
        Append(_docs, _file, "d");
        Append(_docs, _file, "😀");

        Assert.Equal(new DocState(2, "abcd😀"), Restarted().Read(_file));
    }

    [Fact]
    public void Snapshot_is_stored_when_the_version_passes_a_multiple_of_500()
    {
        var file = _store.CreateText(_project, "long.tex", "").Id;
        Update[] Xs(int from, int count) =>
            Enumerable.Range(from, count).Select(i => By("Ayşe", Change.Insert(i, "x", i))).ToArray();
        string Snapshots() => $"SELECT version, length(text) FROM snapshots WHERE item_id = '{file}' ORDER BY version";

        Assert.Equal(PushResult.Accepted, _docs.Push(file, 0, Xs(0, 499)));
        Assert.Equal(["0|0"], Rows(Snapshots()));
        Assert.Equal(PushResult.Accepted, _docs.Push(file, 499, Xs(499, 3)));

        var rows = Rows(Snapshots());
        Assert.Equal(2, rows.Count);
        var parts = rows[1].Split('|');
        Assert.InRange(long.Parse(parts[0]), 500, 502);
        Assert.Equal(parts[0], parts[1]); // one x per version
        Assert.Equal(PushResult.Accepted, _docs.Push(file, 502, Xs(502, 2)));
        Assert.Equal(new DocState(504, new string('x', 504)), Restarted().Read(file));
        Assert.Equal(504, Scalar($"SELECT count(*) FROM updates WHERE item_id = '{file}'"));
    }

    // Edit

    [Fact]
    public void Edit_stores_one_update_of_the_client_server()
    {
        var state = _docs.Edit(_file, "Claude (Ayşe)", text =>
        {
            Assert.Equal("abc", text);
            return new TextEdit(1, 1, "x\ny");
        });

        Assert.Equal(new DocState(1, "ax\nyc"), state);
        Assert.Equal(state, Restarted().Read(_file));
        Assert.Equal(
            ["server|Claude (Ayşe)"], Rows($"SELECT client_id, author FROM updates WHERE item_id = '{_file}'"));
        var changed = Assert.Single(_changed);
        Assert.Equal(0, changed.FromVersion);
        Assert.Equal("server", Assert.Single(changed.Updates).ClientId);
    }

    [Fact]
    public void Edit_that_changes_nothing_stores_nothing()
    {
        var state = _docs.Edit(_file, "Claude (Ayşe)", _ => new TextEdit(0, 1, "a"));

        Assert.Equal(new DocState(0, "abc"), state);
        Assert.Equal(0, StoredUpdates());
        Assert.Empty(Revisions());
        Assert.Empty(_changed);
    }

    [Fact]
    public void Error_of_the_edit_is_passed_on_and_nothing_is_stored()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => _docs.Edit(_file, "Claude (Ayşe)", _ => throw new InvalidOperationException("No such passage.")));

        Assert.Equal("No such passage.", error.Message);
        Assert.Equal(0, StoredUpdates());
        Assert.Empty(_changed);
    }

    [Theory]
    [InlineData(4, 0, "x")]
    [InlineData(0, 0, "a\0b")]
    [InlineData(0, 0, "a\r\n")]
    public void Edit_that_is_not_allowed_throws_FormatException_and_stores_nothing(
        int start, int length, string insert)
    {
        Assert.Throws<FormatException>(
            () => _docs.Edit(_file, "Claude (Ayşe)", _ => new TextEdit(start, length, insert)));

        Assert.Equal(0, StoredUpdates());
        Assert.Equal(new DocState(0, "abc"), _docs.Read(_file));
    }

    [Fact]
    public void Edit_of_a_deleted_file_is_not_found()
    {
        _store.Delete(_file);

        Fails("not_found", NotFound, () => _docs.Edit(_file, "Claude (Ayşe)", _ => new TextEdit(0, 0, "x")));
    }

    // Revisions

    [Fact]
    public void Pushes_of_one_person_close_together_are_one_revision()
    {
        var start = Now();
        Append(_docs, _file, "d");
        _clock.Advance(TimeSpan.FromSeconds(119));
        Append(_docs, _file, "e");

        Assert.Equal(["Ayşe|person|0|2"], Revisions());
        Assert.Equal([$"{start}|{Now()}"], Rows($"SELECT started_at, ended_at FROM revisions WHERE item_id = '{_file}'"));
    }

    [Fact]
    public void Pause_of_2_minutes_starts_a_new_revision()
    {
        Append(_docs, _file, "d");
        _clock.Advance(TimeSpan.FromMinutes(2));
        Append(_docs, _file, "e");

        Assert.Equal(["Ayşe|person|0|1", "Ayşe|person|1|2"], Revisions());
    }

    [Fact]
    public void Revision_that_started_10_minutes_ago_is_not_extended()
    {
        Append(_docs, _file, "d");
        for (var i = 0; i < 6; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(100));
            Append(_docs, _file, "d"); // the last one is exactly 600 seconds after the first
        }

        Assert.Equal(["Ayşe|person|0|6", "Ayşe|person|6|7"], Revisions());
    }

    [Fact]
    public void Another_author_starts_a_new_revision()
    {
        Append(_docs, _file, "d");
        Append(_docs, _file, "e", "Ali");
        Append(_docs, _file, "f");

        Assert.Equal(["Ayşe|person|0|1", "Ali|person|1|2", "Ayşe|person|2|3"], Revisions());
    }

    [Fact]
    public void Every_Edit_is_its_own_revision_of_source_claude()
    {
        const string claude = "Claude (Ayşe)";
        _docs.Edit(_file, claude, _ => new TextEdit(0, 0, "1"));
        _docs.Edit(_file, claude, _ => new TextEdit(0, 0, "2"));
        Append(_docs, _file, "d", claude);

        Assert.Equal(
            [$"{claude}|claude|0|1", $"{claude}|claude|1|2", $"{claude}|person|2|3"], Revisions());
    }

    // Two processes and two threads

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Object_that_is_behind_loads_the_missing_updates_and_answers_stale(long version)
    {
        var other = Restarted();
        other.Read(_file);
        var seen = new List<DocChanged>();
        other.Changed += seen.Add;
        Append(_docs, _file, "d");

        var result = other.Push(_file, version, [By("Ali", Change.Insert(0, "x", 3 + (int)version), "c2")]);

        Assert.Equal(PushResult.Stale, result);
        var changed = Assert.Single(seen);
        Assert.Equal(0, changed.FromVersion);
        Assert.Equal("Ayşe", Assert.Single(changed.Updates).Author);
        Assert.Equal(new DocState(1, "abcd"), other.Read(_file));
        Assert.Equal(PushResult.Accepted, other.Push(_file, 1, [By("Ali", Change.Insert(0, "x", 4), "c2")]));
        Assert.Equal(new DocState(2, "xabcd"), Restarted().Read(_file));
    }

    [Fact]
    public void Edit_on_an_object_that_is_behind_uses_the_newest_text()
    {
        var other = Restarted();
        other.Read(_file);
        Append(_docs, _file, "d");
        var given = "";

        var state = other.Edit(_file, "Claude (Ayşe)", text =>
        {
            given = text;
            return new TextEdit(text.Length, 0, "!");
        });

        Assert.Equal("abcd", given);
        Assert.Equal(new DocState(2, "abcd!"), state);
        Assert.Equal(state, Restarted().Read(_file));
    }

    [Fact]
    public void Open_on_an_object_that_is_behind_gives_what_the_database_holds()
    {
        var other = Restarted();
        other.Read(_file);
        var seen = new List<DocChanged>();
        other.Changed += seen.Add;
        Append(_docs, _file, "d");

        var (state, updates) = Open(other, _file, 1);

        Assert.Equal(new DocState(1, "abcd"), state);
        Assert.Empty(updates);
        Assert.Single(seen); // those connected to this object learn of it too
    }

    [Fact]
    public async Task Two_objects_pushing_at_once_lose_and_double_no_version()
    {
        const int each = 40;
        void Type(LiveDocs docs, string letter)
        {
            var done = 0;
            for (var attempt = 0; done < each && attempt < 2000; attempt++)
            {
                var state = docs.Read(_file);
                var changes = Change.Insert(state.Text.Length, letter, state.Text.Length);
                var result = docs.Push(_file, state.Version, [By(letter, changes, letter)]);
                Assert.True(result is PushResult.Accepted or PushResult.Stale, $"Push answered {result}.");
                done += result == PushResult.Accepted ? 1 : 0;
            }

            Assert.Equal(each, done);
        }

        var second = Restarted();

        await Task.WhenAll(Task.Run(() => Type(_docs, "x")), Task.Run(() => Type(second, "y")));

        var end = Restarted().Read(_file);
        Assert.Equal(2 * each, end.Version);
        Assert.Equal(each, end.Text.Count(c => c == 'x'));
        Assert.Equal(each, end.Text.Count(c => c == 'y'));
        Assert.Equal(2 * each, StoredUpdates());
    }

    [Fact]
    public async Task Changed_comes_in_version_order_from_many_threads()
    {
        var seen = new ConcurrentQueue<DocChanged>();
        _docs.Changed += seen.Enqueue;

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                _docs.Edit(_file, "Claude (Ayşe)", text => new TextEdit(text.Length, 0, "x"));
            }
        })));

        Assert.Equal(Enumerable.Range(0, 80).Select(i => (long)i), seen.Select(one => one.FromVersion));
        Assert.Equal(new DocState(80, "abc" + new string('x', 80)), _docs.Read(_file));
    }

    // Five browsers, broken connections, restarts and two processes

    private sealed class Browser(string id)
    {
        public string Id { get; } = id;
        public string Text { get; set; } = "";
        public long Version { get; set; }
        public int? Server { get; set; } // null: no connection
        public Queue<DocChanged> Inbox { get; } = new();
        public (bool Add, string Line)? Wish { get; set; } // not yet confirmed
        public bool Sent { get; set; }
        public int Made { get; set; }
        public List<string> Lines { get; } = []; // its own confirmed lines
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Five_browsers_end_with_the_same_text_and_nothing_confirmed_is_missing(int seed)
    {
        var random = new Random(seed);
        var file = _store.CreateText(_project, "sim.tex", "").Id;
        var browsers = Enumerable.Range(0, 5).Select(i => new Browser($"c{i}")).ToArray();
        var servers = new LiveDocs[2]; // two processes, as during a restart

        void Start(int number)
        {
            var docs = Restarted();
            docs.Changed += changed =>
            {
                foreach (var browser in browsers.Where(one => one.Server == number))
                {
                    browser.Inbox.Enqueue(changed);
                }
            };
            servers[number] = docs;
        }

        void Disconnect(Browser browser)
        {
            browser.Server = null;
            browser.Inbox.Clear();
            browser.Sent = false;
        }

        void Connect(Browser browser, int number)
        {
            Disconnect(browser);
            var since = browser.Version;
            servers[number].Open(
                file, since, (_, updates) => browser.Inbox.Enqueue(new DocChanged(file, since, updates)));
            browser.Server = number;
        }

        void Receive(Browser browser)
        {
            var changed = browser.Inbox.Dequeue();
            Assert.Equal(browser.Version, changed.FromVersion); // nothing missed, nothing doubled
            foreach (var update in changed.Updates)
            {
                browser.Text = TextChange.Apply(browser.Text, update.Changes);
                browser.Version++;
                if (update.ClientId == browser.Id)
                {
                    var (add, line) = browser.Wish!.Value;
                    if (add)
                    {
                        browser.Lines.Add(line);
                    }
                    else
                    {
                        browser.Lines.Remove(line);
                    }

                    browser.Wish = null;
                    browser.Sent = false;
                }
            }
        }

        void Push(Browser browser)
        {
            var (add, line) = browser.Wish!.Value;
            var text = browser.Text;
            string changes;
            if (add)
            {
                var starts = Enumerable.Range(0, text.Length + 1)
                    .Where(i => i == 0 || text[i - 1] == '\n')
                    .ToArray();
                changes = Change.Insert(starts[random.Next(starts.Length)], line, text.Length);
            }
            else
            {
                changes = Change.Delete(text.IndexOf(line, StringComparison.Ordinal), line.Length, text.Length);
            }

            var result = servers[browser.Server!.Value].Push(
                file, browser.Version, [new Update(browser.Id, browser.Id, changes)]);
            Assert.True(result is PushResult.Accepted or PushResult.Stale, $"Push answered {result}.");
            browser.Sent = result == PushResult.Accepted;
        }

        void Act(Browser browser, bool newWishes)
        {
            if (browser.Server is null)
            {
                Connect(browser, random.Next(2));
            }
            else if (browser.Inbox.Count > 0 && (browser.Sent || browser.Wish is null || random.Next(3) > 0))
            {
                Receive(browser);
            }
            else if (!browser.Sent)
            {
                if (browser.Wish is null && newWishes)
                {
                    var remove = browser.Lines.Count > 0 && random.Next(4) == 0;
                    browser.Wish = remove
                        ? (false, browser.Lines[random.Next(browser.Lines.Count)])
                        : (true, $"{browser.Id}-{++browser.Made}\n");
                }

                // A browser that has not read its messages yet may be behind; the server says stale.
                if (browser.Wish is { } wish && (wish.Add || browser.Text.Contains(wish.Line)))
                {
                    Push(browser);
                }
            }
        }

        Start(0);
        Start(1);
        for (var step = 0; step < 1500; step++)
        {
            var browser = browsers[random.Next(browsers.Length)];
            var chance = random.Next(100);
            if (chance < 4)
            {
                Disconnect(browser);
            }
            else if (chance == 4)
            {
                var number = random.Next(2);
                foreach (var one in browsers.Where(one => one.Server == number))
                {
                    Disconnect(one);
                }

                Start(number);
            }
            else
            {
                Act(browser, newWishes: true);
            }
        }

        for (var step = 0; step < 20_000 && browsers.Any(one => one.Wish is not null); step++)
        {
            Act(browsers[random.Next(browsers.Length)], newWishes: false);
        }

        Assert.All(browsers, browser => Assert.Null(browser.Wish));
        foreach (var browser in browsers)
        {
            Connect(browser, 0);
            while (browser.Inbox.Count > 0)
            {
                Receive(browser);
            }
        }

        var end = Restarted().Read(file);
        Assert.All(browsers, browser => Assert.Equal(end, new DocState(browser.Version, browser.Text)));
        var expected = browsers.SelectMany(one => one.Lines).Order(StringComparer.Ordinal).ToList();
        var found = end.Text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line + "\n")
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, found);
    }
}
