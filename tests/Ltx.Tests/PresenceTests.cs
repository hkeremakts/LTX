using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>Who is where: the people of a project and their cursors, as a browser sees them.</summary>
public sealed class PresenceTests : IAsyncLifetime
{
    private const WebSocketCloseStatus WrongInput = (WebSocketCloseStatus)4000;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TestApp _app = new();
    private readonly List<Peer> _peers = [];
    private string _token = "";
    private string _project = "";
    private string _file = "";

    private ProjectStore Store => _app.Services.GetRequiredService<ProjectStore>();

    private LiveDocs Docs => _app.Services.GetRequiredService<LiveDocs>();

    private LiveHub Hub => _app.Services.GetRequiredService<LiveHub>();

    public async Task InitializeAsync()
    {
        _token = (await _app.NoCookies().Setup(_app.Code, _app.Password)).Token();
        _project = Store.CreateProject("Paper").Id;
        _file = Store.CreateText(_project, "a.tex", "abc").Id;
    }

    public Task DisposeAsync()
    {
        foreach (var peer in _peers)
        {
            peer.Socket.Dispose();
        }

        _app.Dispose();
        return Task.CompletedTask;
    }

    private sealed record Seen(string Connection, string Name, int Color, string? Item, bool Claude);

    private static string Type(JsonElement message) => message.GetProperty("type").GetString()!;

    private static List<Seen> List(JsonElement message) => message.GetProperty("people").EnumerateArray()
        .Select(one => new Seen(
            one.GetProperty("connection").GetString()!,
            one.GetProperty("name").GetString()!,
            one.GetProperty("color").GetInt32(),
            one.GetProperty("item").GetString(),
            one.GetProperty("claude").GetBoolean()))
        .ToList();

    private sealed class Peer(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;

        public string Id { get; set; } = "";

        /// <summary>The colour in the first list of people.</summary>
        public int Color { get; set; }

        public Task Send(object message) => SendRaw(JsonSerializer.Serialize(message));

        public async Task SendRaw(string text)
        {
            using var timeout = new CancellationTokenSource(Patience);
            await Socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, timeout.Token);
        }

        /// <summary>The next message, or null if the server closed the socket.</summary>
        public async Task<JsonElement?> Next(string waitingFor)
        {
            using var timeout = new CancellationTokenSource(Patience);
            using var message = new MemoryStream();
            var piece = new byte[65536];
            try
            {
                while (true)
                {
                    var part = await Socket.ReceiveAsync(new ArraySegment<byte>(piece), timeout.Token);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        return null;
                    }

                    message.Write(piece, 0, part.Count);
                    if (part.EndOfMessage)
                    {
                        return JsonDocument.Parse(message.ToArray()).RootElement;
                    }
                }
            }
            catch (Exception error) when (timeout.IsCancellationRequested || error is IOException)
            {
                Assert.Fail($"Waited in vain for {waitingFor}.");
                return null;
            }
        }

        public async Task<JsonElement> Expect(string type)
        {
            var message = await Next(type);
            Assert.True(message is not null, $"Expected {type}, but the server closed the socket.");
            Assert.True(Type(message.Value) == type, $"Expected {type}, got {message.Value.GetRawText()}");
            return message.Value;
        }

        /// <summary>Skips other messages until a list of people that fits.</summary>
        public async Task<List<Seen>> People(Func<List<Seen>, bool> fits, string waitingFor)
        {
            var last = "no list of people";
            while (true)
            {
                var message = await Next($"{waitingFor}; last seen: {last}");
                Assert.True(message is not null, $"Waited for {waitingFor}, but the server closed the socket.");
                if (Type(message.Value) != "people")
                {
                    continue;
                }

                last = message.Value.GetRawText();
                var people = List(message.Value);
                if (fits(people))
                {
                    return people;
                }
            }
        }

        /// <summary>Everything that was sent to this peer and not read yet.</summary>
        public async Task<List<JsonElement>> Sync()
        {
            await Send(new { type = "ping" });
            var messages = new List<JsonElement>();
            while (true)
            {
                var message = await Next("pong");
                Assert.True(message is not null, "The server closed the socket, it must stay open.");
                if (Type(message.Value) == "pong")
                {
                    return messages;
                }

                messages.Add(message.Value);
            }
        }

        public async Task<List<JsonElement>> Cursors() =>
            (await Sync()).Where(message => Type(message) == "cursor").ToList();

        public async Task<WebSocketCloseStatus?> Closed()
        {
            while (await Next("the close") is not null)
            {
                // Messages before the close do not matter.
            }

            return Socket.CloseStatus;
        }

        public async Task Leave()
        {
            using var timeout = new CancellationTokenSource(Patience);
            await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
        }
    }

    /// <summary>A peer that has said hello and read welcome, tree and the first list of people.</summary>
    private async Task<Peer> Join(string name, string? project = null)
    {
        var sockets = _app.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request =>
        {
            request.Headers.Origin = "http://localhost";
            request.Headers.Cookie = $"{Auth.CookieName}={_token}";
        };
        using var timeout = new CancellationTokenSource(Patience);
        var peer = new Peer(await sockets.ConnectAsync(
            new Uri($"ws://localhost/ws?project={project ?? _project}"), timeout.Token));
        _peers.Add(peer);
        await peer.Send(new { type = "hello", name });
        peer.Id = (await peer.Expect("welcome")).GetProperty("connection").GetString()!;
        await peer.Expect("tree");
        var people = List(await peer.Expect("people"));
        peer.Color = Of(people, peer).Color;
        return peer;
    }

    /// <summary>Opens a file and reads everything that comes with it.</summary>
    private static async Task<List<JsonElement>> Open(Peer peer, string item)
    {
        await peer.Send(new { type = "open", item });
        var messages = await peer.Sync();
        Assert.Contains("doc", messages.Select(Type));
        return messages;
    }

    private async Task<Peer> JoinAndOpen(string name, string? file = null)
    {
        var peer = await Join(name);
        await Open(peer, file ?? _file);
        return peer;
    }

    private static async Task Drain(params Peer[] peers)
    {
        foreach (var peer in peers)
        {
            await peer.Sync();
        }
    }

    private static object Cursor(string item, long version, long anchor, long head) =>
        new { type = "cursor", item, version, anchor, head };

    private static void AssertCursor(
        JsonElement message, string connection, string item, long version, long anchor, long head)
    {
        Assert.Equal("cursor", Type(message));
        Assert.Equal(connection, message.GetProperty("connection").GetString());
        Assert.Equal(item, message.GetProperty("item").GetString());
        Assert.Equal(version, message.GetProperty("version").GetInt64());
        Assert.Equal(anchor, message.GetProperty("anchor").GetInt64());
        Assert.Equal(head, message.GetProperty("head").GetInt64());
    }

    private static Seen Of(List<Seen> people, Peer peer) =>
        Assert.Single(people, one => one.Connection == peer.Id);

    // People

    [Fact]
    public async Task People_lists_everybody_in_the_project_sorted_by_name()
    {
        var can = await Join("Can");
        var ali = await Join("Ali");
        var ayse = await Join("Ayşe");

        var people = await can.People(list => list.Count == 3, "three people");

        Assert.Equal(["Ali", "Ayşe", "Can"], people.Select(one => one.Name).ToList());
        Assert.Equal([ali.Id, ayse.Id, can.Id], people.Select(one => one.Connection).ToList());
        Assert.All(people, one => Assert.Null(one.Item));
        Assert.All(people, one => Assert.False(one.Claude));
    }

    [Fact]
    public async Task Same_name_in_two_tabs_appears_twice_with_a_number()
    {
        var first = await Join("Ayşe");
        await Join("Ayşe");

        var people = await first.People(list => list.Count == 2, "two people");

        Assert.Equal(["Ayşe", "Ayşe 2"], people.Select(one => one.Name).ToList());
    }

    [Fact]
    public async Task People_of_another_project_are_not_listed_and_not_told()
    {
        var here = await Join("Ayşe");
        var other = Store.CreateProject("Other");
        var elsewhere = await Join("Ali", other.Id);

        Assert.Empty(await here.Sync());
        await Open(elsewhere, other.MainFileId!);
        Assert.Empty(await here.Sync());
    }

    [Fact]
    public async Task Name_of_40_characters_is_sent_whole()
    {
        var name = new string('a', 40);
        var peer = await Join("Ayşe");
        await Join(name);

        var people = await peer.People(list => list.Count == 2, "two people");

        Assert.Contains(name, people.Select(one => one.Name));
    }

    [Fact]
    public async Task Opening_a_file_tells_everyone_which_file_each_has_open()
    {
        var ayse = await Join("Ayşe");
        var ali = await Join("Ali");
        await Drain(ayse, ali);

        await ayse.Send(new { type = "open", item = _file });

        foreach (var peer in new[] { ayse, ali })
        {
            var people = await peer.People(list => list.Any(one => one.Item is not null), "the open file");
            Assert.Equal(_file, Of(people, ayse).Item);
            Assert.Null(Of(people, ali).Item);
        }
    }

    [Fact]
    public async Task Opening_something_that_cannot_be_shown_tells_that_the_file_is_closed()
    {
        var binary = Store.CreateBinary(_project, "a.png", [1]).Id;
        var ayse = await JoinAndOpen("Ayşe");
        var ali = await Join("Ali");
        await Drain(ayse, ali);

        await ayse.Send(new { type = "open", item = binary });

        var people = await ali.People(list => list.Count == 2, "the list after the file was left");
        Assert.Null(Of(people, ayse).Item);
    }

    [Fact]
    public async Task Deleting_the_open_file_tells_everyone_that_nobody_has_it_open()
    {
        var ayse = await JoinAndOpen("Ayşe");
        var ali = await Join("Ali");
        await Drain(ayse, ali);

        Store.Delete(_file);

        var people = await ali.People(list => list.Count == 2, "the list after the delete");
        Assert.Null(Of(people, ayse).Item);
    }

    [Fact]
    public async Task Opening_the_same_file_twice_shows_one_mark_and_never_none()
    {
        var ayse = await JoinAndOpen("Ayşe");
        var ali = await Join("Ali");
        await Drain(ayse, ali);

        await Open(ayse, _file);

        foreach (var message in (await ali.Sync()).Where(message => Type(message) == "people"))
        {
            Assert.Equal(_file, Of(List(message), ayse).Item);
        }
    }

    [Fact]
    public async Task Closed_connection_disappears_at_once()
    {
        var ayse = await Join("Ayşe");
        var ali = await Join("Ali");
        await Drain(ayse, ali);

        await ali.Leave();

        var people = await ayse.People(list => list.Count == 1, "the list without the one who left");
        Assert.Equal(ayse.Id, people[0].Connection);
    }

    [Fact]
    public async Task Connection_that_is_cut_off_disappears_at_once()
    {
        var ayse = await Join("Ayşe");
        var ali = await Join("Ali");
        await Drain(ayse, ali);

        ali.Socket.Abort();

        await ayse.People(list => list.Count == 1, "the list without the one who was cut off");
    }

    // Colours

    [Fact]
    public async Task Colours_are_the_lowest_free_ones_and_after_eight_the_least_used()
    {
        var peers = new List<Peer>();
        for (var i = 0; i < 10; i++)
        {
            peers.Add(await Join($"P{i}"));
        }

        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 0, 1], peers.Select(peer => peer.Color).ToList());

        // Colour 5 is now used by nobody.
        await peers[9].Sync();
        await peers[5].Leave();
        await peers[9].People(list => list.All(one => one.Connection != peers[5].Id), "the list without P5");
        Assert.Equal(5, (await Join("Next")).Color);

        // All are used; 0 once (by P8) as P0 leaves, 1 twice.
        await peers[9].Sync();
        await peers[0].Leave();
        await peers[9].People(list => list.All(one => one.Connection != peers[0].Id), "the list without P0");
        Assert.Equal(0, (await Join("Last")).Color);
    }

    [Fact]
    public async Task Colours_are_counted_per_project_and_stay_with_their_person()
    {
        var other = Store.CreateProject("Other").Id;
        var first = await Join("Ayşe");
        var second = await Join("Ali");
        var elsewhere = await Join("Can", other);
        await second.Sync();

        await first.Leave();
        var people = await second.People(list => list.Count == 1, "one person");

        Assert.Equal((0, 1, 0), (first.Color, second.Color, elsewhere.Color));
        Assert.Equal(1, people[0].Color);
    }

    [Fact]
    public async Task Thirty_people_in_one_project_are_all_listed()
    {
        for (var i = 0; i < 29; i++)
        {
            await Join($"P{i:00}");
        }

        var last = await Join("P29");
        await last.Send(new { type = "open", item = _file });
        var people = await last.People(list => list.Any(one => one.Item == _file), "the list of thirty");

        Assert.Equal(30, people.Count);
        Assert.Equal(Enumerable.Range(0, 30).Select(i => $"P{i:00}").ToList(), people.Select(one => one.Name).ToList());
        var uses = people.GroupBy(one => one.Color).Select(group => group.Count()).ToList();
        Assert.Equal(8, uses.Count);
        Assert.InRange(uses.Max() - uses.Min(), 0, 1);
    }

    // Cursors

    [Fact]
    public async Task Cursor_goes_to_the_others_who_have_the_file_open()
    {
        var sender = await JoinAndOpen("Ayşe");
        var reader = await JoinAndOpen("Ali");
        var bystander = await Join("Can");
        await Drain(sender, reader, bystander);

        await sender.Send(Cursor(_file, 0, 2, 1));

        Assert.Empty(await sender.Cursors());
        AssertCursor(Assert.Single(await reader.Cursors()), sender.Id, _file, 0, 2, 1);
        Assert.Empty(await bystander.Cursors());
    }

    [Fact]
    public async Task The_same_cursor_twice_is_sent_on_once()
    {
        var sender = await JoinAndOpen("Ayşe");
        var reader = await JoinAndOpen("Ali");
        await Drain(sender, reader);

        await sender.Send(Cursor(_file, 0, 1, 1));
        await sender.Send(Cursor(_file, 0, 1, 1));
        await sender.Send(Cursor(_file, 0, 1, 2));
        await sender.Sync();

        var cursors = await reader.Cursors();
        Assert.Equal(2, cursors.Count);
        AssertCursor(cursors[0], sender.Id, _file, 0, 1, 1);
        AssertCursor(cursors[1], sender.Id, _file, 0, 1, 2);
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(-1, 0, 0)]
    [InlineData(0, -1, 0)]
    [InlineData(0, 0, -1)]
    [InlineData(0, 4, 0)]
    [InlineData(0, 0, 4)]
    [InlineData(0, 3000000000L, 0)]
    public async Task Cursor_with_a_wrong_version_or_position_is_dropped_silently(long version, long anchor, long head)
    {
        var sender = await JoinAndOpen("Ayşe");
        var reader = await JoinAndOpen("Ali");
        await Drain(sender, reader);

        await sender.Send(Cursor(_file, version, anchor, head));

        Assert.Empty(await sender.Sync());
        Assert.Empty(await reader.Cursors());
    }

    [Fact]
    public async Task Cursor_at_the_end_of_the_text_and_in_an_empty_file_is_sent_on()
    {
        var empty = Store.CreateText(_project, "empty.tex", "").Id;
        var sender = await JoinAndOpen("Ayşe");
        var reader = await JoinAndOpen("Ali");
        await Drain(sender, reader);

        await sender.Send(Cursor(_file, 0, 3, 3));
        await sender.Sync();
        AssertCursor(Assert.Single(await reader.Cursors()), sender.Id, _file, 0, 3, 3);

        await Open(sender, empty);
        await Open(reader, empty);
        await Drain(sender, reader);
        await sender.Send(Cursor(empty, 0, 0, 0));
        await sender.Sync();
        AssertCursor(Assert.Single(await reader.Cursors()), sender.Id, empty, 0, 0, 0);
    }

    [Fact]
    public async Task Cursor_for_a_file_that_the_sender_has_not_open_is_dropped()
    {
        var second = Store.CreateText(_project, "b.tex", "xyz").Id;
        var foreign = Store.CreateProject("Other").MainFileId!;
        var sender = await JoinAndOpen("Ayşe");
        var reader = await JoinAndOpen("Ali", second);
        await Drain(sender, reader);

        await sender.Send(Cursor(second, 0, 1, 1));
        await sender.Send(Cursor(foreign, 0, 0, 0));
        await sender.Send(Cursor("0000000000000000", 0, 0, 0));

        Assert.Empty(await sender.Sync());
        Assert.Empty(await reader.Cursors());
    }

    [Theory]
    [InlineData("""{"type":"cursor","version":0,"anchor":0,"head":0}""")]
    [InlineData("""{"type":"cursor","item":"x","anchor":0,"head":0}""")]
    [InlineData("""{"type":"cursor","item":"x","version":0,"head":0}""")]
    [InlineData("""{"type":"cursor","item":"x","version":0,"anchor":0}""")]
    [InlineData("""{"type":"cursor","item":"x","version":"0","anchor":0,"head":0}""")]
    [InlineData("""{"type":"cursor","item":"x","version":0,"anchor":"0","head":0}""")]
    [InlineData("""{"type":"cursor","item":"x","version":0,"anchor":0,"head":1.5}""")]
    public async Task Cursor_message_with_a_missing_or_wrong_field_closes_with_4000(string message)
    {
        var peer = await Join("Ayşe");

        await peer.SendRaw(message);

        Assert.Equal(WrongInput, await peer.Closed());
    }

    [Fact]
    public async Task Whoever_opens_the_file_gets_the_known_cursors_after_the_text()
    {
        var sender = await JoinAndOpen("Ayşe");
        await sender.Send(Cursor(_file, 0, 1, 2));
        await sender.Sync();
        var late = await Join("Ali");

        var opened = (await Open(late, _file)).Where(message => Type(message) != "people").ToList();
        await late.Send(new { type = "open", item = _file, version = 0 });
        var again = (await late.Sync()).Where(message => Type(message) != "people").ToList();

        Assert.Equal(["doc", "cursor"], opened.Select(Type).ToList());
        AssertCursor(opened[1], sender.Id, _file, 0, 1, 2);
        Assert.Equal(["updates", "cursor"], again.Select(Type).ToList());
        AssertCursor(again[1], sender.Id, _file, 0, 1, 2);
    }

    [Fact]
    public async Task Cursor_of_an_older_version_is_not_sent_to_whoever_opens()
    {
        var sender = await JoinAndOpen("Ayşe");
        await sender.Send(Cursor(_file, 0, 1, 1));
        await sender.Sync();
        Docs.Edit(_file, "Claude (Ali)", _ => new TextEdit(0, 0, "x"));
        var late = await Join("Ali");

        var opened = await Open(late, _file);

        Assert.DoesNotContain("cursor", opened.Select(Type));
    }

    [Fact]
    public async Task Cursor_of_someone_who_left_or_opened_another_file_is_not_sent_to_whoever_opens()
    {
        var second = Store.CreateText(_project, "b.tex", "").Id;
        var leaver = await JoinAndOpen("Ayşe");
        var mover = await JoinAndOpen("Can");
        await leaver.Send(Cursor(_file, 0, 1, 1));
        await mover.Send(Cursor(_file, 0, 2, 2));
        await Drain(leaver, mover);
        await Open(mover, second);
        var late = await Join("Ali");
        await leaver.Leave();
        await late.People(list => list.All(one => one.Connection != leaver.Id), "the list without the leaver");

        var opened = await Open(late, _file);

        Assert.DoesNotContain("cursor", opened.Select(Type));
    }

    [Fact]
    public async Task Cursor_never_arrives_before_the_change_it_belongs_to()
    {
        var sender = await JoinAndOpen("Ayşe");
        var reader = await JoinAndOpen("Ali");
        await Drain(sender, reader);
        var text = "abc";

        for (var version = 0; version < 20; version++)
        {
            var changes = JsonDocument.Parse(Change.Insert(text.Length, "x", text.Length)).RootElement;
            text += "x";
            var update = new { clientId = "c1", changes };
            await sender.Send(new { type = "push", item = _file, version, updates = new[] { update } });
            await sender.Send(Cursor(_file, version + 1, text.Length, text.Length));
        }

        await sender.Sync();
        var messages = (await reader.Sync()).Where(message => Type(message) != "people").ToList();

        Assert.Equal(
            Enumerable.Range(0, 20).SelectMany(_ => new[] { "updates", "cursor" }).ToList(),
            messages.Select(Type).ToList());
    }

    [Fact]
    public async Task Look_shows_the_newest_text_and_holds_up_changes_until_it_is_done()
    {
        Docs.Edit(_file, "Claude (Ali)", _ => new TextEdit(3, 0, "d"));
        DocState? seen = null;
        Task? edit = null;

        Docs.Look(_file, state =>
        {
            seen = state;
            edit = Task.Run(() => Docs.Edit(_file, "Claude (Ali)", _ => new TextEdit(0, 0, "x")));
            Assert.False(edit.Wait(TimeSpan.FromMilliseconds(300)), "A change must wait until Look is done.");
        });
        await edit!.WaitAsync(Patience);

        Assert.Equal(new DocState(1, "abcd"), seen);
        Assert.Equal(new DocState(2, "xabcd"), Docs.Read(_file));
    }

    [Fact]
    public void Look_at_a_deleted_file_is_refused_like_opening_it()
    {
        Store.Delete(_file);

        var error = Assert.Throws<StoreException>(() => Docs.Look(_file, _ => Assert.Fail("Nothing to look at.")));

        Assert.Equal("not_found", error.Code);
    }

    // Claude

    [Fact]
    public async Task Claude_is_listed_with_its_file_and_its_cursor()
    {
        var reader = await JoinAndOpen("Ayşe");
        var bystander = await Join("Ali");
        await Drain(reader, bystander);

        Hub.ShowClaude(_project, "Can", _file, 2, 0);

        var messages = await reader.Sync();
        var people = List(Assert.Single(messages, message => Type(message) == "people"));
        var claude = Assert.Single(people, one => one.Claude);
        Assert.Equal(new Seen("claude:Can", "Claude (Can)", claude.Color, _file, true), claude);
        Assert.Equal(["Ali", "Ayşe", "Claude (Can)"], people.Select(one => one.Name).ToList());
        Assert.Equal([0, 1, 2], people.Select(one => one.Color).Order().ToList());
        var cursor = Assert.Single(messages, message => Type(message) == "cursor");
        AssertCursor(cursor, "claude:Can", _file, 0, 2, 2);
        Assert.Empty(await bystander.Cursors());
    }

    [Fact]
    public async Task Claude_and_its_cursor_are_there_for_whoever_comes_later()
    {
        Hub.ShowClaude(_project, "Can", _file, 2, 0);
        var late = await Join("Ayşe");

        var opened = await Open(late, _file);

        var cursor = Assert.Single(opened, message => Type(message) == "cursor");
        AssertCursor(cursor, "claude:Can", _file, 0, 2, 2);
        var people = List(opened.Last(message => Type(message) == "people"));
        Assert.Contains("claude:Can", people.Select(one => one.Connection));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 4)]
    [InlineData(0, -1)]
    public async Task Claude_cursor_that_does_not_fit_is_dropped(long version, int position)
    {
        var reader = await JoinAndOpen("Ayşe");

        Hub.ShowClaude(_project, "Can", _file, position, version);

        var messages = await reader.Sync();
        Assert.DoesNotContain("cursor", messages.Select(Type));
        var people = List(Assert.Single(messages, message => Type(message) == "people"));
        Assert.Single(people, one => one.Claude);
    }

    [Fact]
    public async Task Claude_disappears_60_seconds_after_the_call()
    {
        var reader = await JoinAndOpen("Ayşe");
        Hub.ShowClaude(_project, "Can", _file, 2, 0);
        await reader.Sync();

        _app.Clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Empty(await reader.Sync());
        _app.Clock.Advance(TimeSpan.FromSeconds(2));

        await reader.People(list => list.All(one => !one.Claude), "the list without Claude");
        var late = await Join("Ali");
        Assert.DoesNotContain("cursor", (await Open(late, _file)).Select(Type));
    }

    [Fact]
    public async Task Claude_stays_60_seconds_after_the_last_call_and_is_listed_once()
    {
        var second = Store.CreateText(_project, "b.tex", "").Id;
        var reader = await Join("Ayşe");
        Hub.ShowClaude(_project, "Can", _file, 0, 0);
        _app.Clock.Advance(TimeSpan.FromSeconds(40));
        await reader.Sync();

        Hub.ShowClaude(_project, "Can", second, 0, 0);
        var moved = await reader.People(list => list.Any(one => one.Item == second), "Claude in the second file");
        _app.Clock.Advance(TimeSpan.FromSeconds(40));
        var meanwhile = await reader.Sync();
        _app.Clock.Advance(TimeSpan.FromSeconds(21));

        Assert.Single(moved, one => one.Claude);
        Assert.Empty(meanwhile);
        await reader.People(list => list.All(one => !one.Claude), "the list without Claude");
    }
}
