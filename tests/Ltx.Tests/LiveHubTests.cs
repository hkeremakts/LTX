using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ltx.Tests;

/// <summary>The WebSocket of the app, as a browser sees it.</summary>
public sealed class LiveHubTests : IAsyncLifetime
{
    private const string Refused = "This change could not be saved.";
    private const WebSocketCloseStatus WrongInput = (WebSocketCloseStatus)4000;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TestApp _app = new();
    private readonly List<Peer> _peers = [];
    private string _token = "";
    private string _project = "";
    private string _file = "";

    private ProjectStore Store => _app.Services.GetRequiredService<ProjectStore>();

    private LiveDocs Docs => _app.Services.GetRequiredService<LiveDocs>();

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

    private sealed class Peer(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;

        public Task Send(object message) => SendRaw(JsonSerializer.Serialize(message));

        public async Task SendRaw(string text, WebSocketMessageType type = WebSocketMessageType.Text)
        {
            using var timeout = new CancellationTokenSource(Patience);
            await Socket.SendAsync(Encoding.UTF8.GetBytes(text), type, true, timeout.Token);
        }

        /// <summary>
        /// The next message, or null if the server closed the socket. The lists of people may come
        /// at any time and are tested in PresenceTests, so they are passed over here.
        /// </summary>
        public async Task<JsonElement?> Next()
        {
            while (true)
            {
                var message = await Receive();
                if (message is null || !IsPeople(message.Value))
                {
                    return message;
                }
            }
        }

        private async Task<JsonElement?> Receive()
        {
            using var timeout = new CancellationTokenSource(Patience);
            using var message = new MemoryStream();
            var piece = new byte[65536];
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

        public async Task<JsonElement> Expect(string type)
        {
            var message = await Next();
            Assert.True(message is not null, $"Expected {type}, but the server closed the socket.");
            var found = message.Value.GetProperty("type").GetString();
            Assert.True(found == type, $"Expected {type}, got {message.Value.GetRawText()}");
            return message.Value;
        }

        /// <summary>Fails if anything was sent to this peer that it has not read.</summary>
        public async Task NothingElse()
        {
            await Send(new { type = "ping" });
            await Expect("pong");
        }

        /// <summary>Reads until the server closes and gives the code of the close.</summary>
        public async Task<WebSocketCloseStatus?> Closed()
        {
            try
            {
                while (await Next() is not null)
                {
                    // Messages before the close do not matter.
                }
            }
            catch (Exception error) when (error is WebSocketException or IOException)
            {
                return null; // closed without a closing message
            }

            return Socket.CloseStatus;
        }
    }

    private static bool IsPeople(JsonElement message) =>
        message.GetProperty("type").GetString() == "people";

    private async Task<Peer> Connect(string? project = null, string? token = null)
    {
        var sockets = _app.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request =>
        {
            request.Headers.Origin = "http://localhost";
            request.Headers.Cookie = $"{Auth.CookieName}={token ?? _token}";
        };
        using var timeout = new CancellationTokenSource(Patience);
        var socket = await sockets.ConnectAsync(
            new Uri($"ws://localhost/ws?project={project ?? _project}"), timeout.Token);
        var peer = new Peer(socket);
        _peers.Add(peer);
        return peer;
    }

    /// <summary>A peer that has said hello and read welcome and tree.</summary>
    private async Task<Peer> Join(string name, string? project = null)
    {
        var peer = await Connect(project);
        await peer.Send(new { type = "hello", name });
        await peer.Expect("welcome");
        await peer.Expect("tree");
        return peer;
    }

    private async Task<Peer> JoinAndOpen(string name, string? file = null)
    {
        var peer = await Join(name);
        await peer.Send(new { type = "open", item = file ?? _file });
        await peer.Expect("doc");
        return peer;
    }

    private static object Push(string item, long version, params string[] changes) => new
    {
        type = "push",
        item,
        version,
        updates = changes.Select(one => new { clientId = "c1", changes = JsonDocument.Parse(one).RootElement }),
    };

    private static string Text(JsonElement message, string name) => message.GetProperty(name).GetString()!;

    private static long Number(JsonElement message, string name) => message.GetProperty(name).GetInt64();

    private static List<JsonElement> Updates(JsonElement message) =>
        message.GetProperty("updates").EnumerateArray().ToList();

    // Joining

    [Fact]
    public async Task Hello_is_answered_with_welcome_and_the_tree()
    {
        var peer = await Connect();

        await peer.Send(new { type = "hello", name = " Ayşe " });

        var welcome = await peer.Expect("welcome");
        Assert.Equal("Ayşe", Text(welcome, "name"));
        Assert.NotEqual("", Text(welcome, "connection"));
        var tree = await peer.Expect("tree");
        Assert.Equal(_project, Text(tree.GetProperty("project"), "id"));
        Assert.Equal("Paper", Text(tree.GetProperty("project"), "name"));
        Assert.Equal(
            ["CLAUDE.md", "a.tex", "main.tex"],
            tree.GetProperty("items").EnumerateArray().Select(item => Text(item, "path")).ToList());
    }

    [Fact]
    public async Task Name_that_is_in_use_in_the_project_gets_a_number()
    {
        var other = Store.CreateProject("Other").Id;
        var names = new List<string>();

        foreach (var project in new[] { _project, _project, _project, other })
        {
            var peer = await Connect(project);
            await peer.Send(new { type = "hello", name = "Ayşe" });
            names.Add(Text(await peer.Expect("welcome"), "name"));
        }

        Assert.Equal(["Ayşe", "Ayşe 2", "Ayşe 3", "Ayşe"], names);
    }

    [Fact]
    public async Task Name_of_40_characters_is_accepted() => await Join(new string('a', 40));

    [Theory]
    [InlineData("""{"type":"hello","name":""}""")]
    [InlineData("""{"type":"hello","name":"   "}""")]
    [InlineData("""{"type":"hello","name":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")]
    [InlineData("""{"type":"hello","name":"a\u0007b"}""")]
    [InlineData("""{"type":"hello","name":5}""")]
    [InlineData("""{"type":"hello"}""")]
    [InlineData("""{"type":"ping"}""")]
    [InlineData("""{"type":"open","item":"x"}""")]
    public async Task Wrong_first_message_closes_with_4000(string message)
    {
        var peer = await Connect();

        await peer.SendRaw(message);

        Assert.Equal(WrongInput, await peer.Closed());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1]")]
    [InlineData("{}")]
    [InlineData("""{"type":"dance"}""")]
    [InlineData("""{"type":"open"}""")]
    [InlineData("""{"type":"open","item":5}""")]
    [InlineData("""{"type":"open","item":"x","version":-1}""")]
    [InlineData("""{"type":"push","item":"x","version":"0","updates":[]}""")]
    [InlineData("""{"type":"push","item":"x","version":0}""")]
    [InlineData("""{"type":"push","item":"x","version":0,"updates":[{"changes":[]}]}""")]
    public async Task Wrong_message_closes_with_4000(string message)
    {
        var peer = await Join("Ayşe");

        await peer.SendRaw(message);

        Assert.Equal(WrongInput, await peer.Closed());
    }

    [Fact]
    public async Task Binary_message_closes_with_4000()
    {
        var peer = await Join("Ayşe");

        await peer.SendRaw("""{"type":"ping"}""", WebSocketMessageType.Binary);

        Assert.Equal(WrongInput, await peer.Closed());
    }

    [Fact]
    public async Task Message_over_4_MB_closes_with_4000()
    {
        var peer = await Join("Ayşe");

        await peer.SendRaw($$"""{"type":"ping","more":"{{new string('a', 5 * 1024 * 1024)}}"}""");

        Assert.Equal(WrongInput, await peer.Closed());
    }

    [Fact]
    public async Task Large_message_below_4_MB_is_read()
    {
        var peer = await JoinAndOpen("Ayşe");
        var line = new string('a', 1_900_000);

        await peer.Send(Push(_file, 0, Change.Insert(3, line, 3)));

        await peer.Expect("updates");
        Assert.Equal("abc" + line, Docs.Read(_file).Text);
    }

    [Theory]
    [InlineData("0000000000000000")]
    [InlineData("")]
    public async Task Unknown_project_closes_with_4000(string project)
    {
        var peer = await Connect(project);

        await peer.Send(new { type = "hello", name = "Ayşe" });

        Assert.Equal(WrongInput, await peer.Closed());
    }

    [Fact]
    public async Task Ping_is_answered_with_pong()
    {
        var peer = await Join("Ayşe");

        await peer.NothingElse();
    }

    // Opening

    [Fact]
    public async Task Open_answers_with_the_document_and_again_with_a_fresh_one()
    {
        var peer = await Join("Ayşe");

        await peer.Send(new { type = "open", item = _file });
        var first = await peer.Expect("doc");
        Docs.Edit(_file, "Claude (Ali)", _ => new TextEdit(3, 0, "d"));
        await peer.Expect("updates");
        await peer.Send(new { type = "open", item = _file });
        var second = await peer.Expect("doc");

        Assert.Equal(_file, Text(first, "item"));
        Assert.Equal(0, Number(first, "version"));
        Assert.Equal("abc", Text(first, "text"));
        Assert.Equal(1, Number(second, "version"));
        Assert.Equal("abcd", Text(second, "text"));
        await peer.NothingElse();
    }

    [Fact]
    public async Task Open_with_a_version_answers_with_the_missing_updates()
    {
        Docs.Edit(_file, "Claude (Ali)", _ => new TextEdit(3, 0, "d"));
        var peer = await Join("Ayşe");

        await peer.Send(new { type = "open", item = _file, version = 0 });
        var missing = await peer.Expect("updates");
        await peer.Send(new { type = "open", item = _file, version = 1 });
        var none = await peer.Expect("updates");

        Assert.Equal(_file, Text(missing, "item"));
        Assert.Equal(0, Number(missing, "from"));
        var update = Assert.Single(Updates(missing));
        Assert.Equal("server", Text(update, "clientId"));
        Assert.Equal("Claude (Ali)", Text(update, "author"));
        Assert.Equal("abcd", TextChange.Apply("abc", update.GetProperty("changes").GetRawText()));
        Assert.Equal(1, Number(none, "from"));
        Assert.Empty(Updates(none));
    }

    [Fact]
    public async Task Open_with_a_version_above_the_servers_is_rejected()
    {
        var peer = await Join("Ayşe");

        await peer.Send(new { type = "open", item = _file, version = 1 });

        var rejected = await peer.Expect("rejected");
        Assert.Equal(_file, Text(rejected, "item"));
        Assert.Equal(Refused, Text(rejected, "message"));
    }

    [Fact]
    public async Task Only_living_text_files_of_the_own_project_can_be_opened_or_changed()
    {
        var other = Store.CreateProject("Other");
        var binary = Store.CreateBinary(_project, "a.png", [1]).Id;
        var folder = Store.CreateFolder(_project, "f").Id;
        var peer = await Join("Ayşe");

        foreach (var item in new[] { other.MainFileId!, binary, folder, "0000000000000000" })
        {
            await peer.Send(new { type = "open", item });
            Assert.Equal(item, Text(await peer.Expect("closed"), "item"));
        }

        await peer.Send(Push(other.MainFileId!, 0, """[[0,"x"]]"""));
        Assert.Equal(other.MainFileId, Text(await peer.Expect("closed"), "item"));
        Assert.Equal(0, Docs.Read(other.MainFileId!).Version);
    }

    [Fact]
    public async Task Opening_another_file_replaces_the_open_one()
    {
        var second = Store.CreateText(_project, "b.tex", "").Id;
        var peer = await JoinAndOpen("Ali");
        // The new file above came before this peer joined, so no tree is waiting.
        await peer.Send(new { type = "open", item = second });
        await peer.Expect("doc");

        Docs.Edit(_file, "Claude (Ali)", _ => new TextEdit(0, 0, "x"));

        await peer.NothingElse();
    }

    // Pushing

    [Fact]
    public async Task Accepted_push_reaches_all_who_have_the_file_open_the_sender_included()
    {
        var sender = await JoinAndOpen("Ayşe");
        var reader = await JoinAndOpen("Ali");
        var bystander = await Join("Can");

        object[] changes = [3, new object[] { 0, "d" }];
        var forged = new { clientId = "c1", author = "Somebody else", changes };
        await sender.Send(new { type = "push", item = _file, version = 0, updates = new[] { forged } });

        foreach (var peer in new[] { sender, reader })
        {
            var message = await peer.Expect("updates");
            Assert.Equal(_file, Text(message, "item"));
            Assert.Equal(0, Number(message, "from"));
            var update = Assert.Single(Updates(message));
            Assert.Equal("c1", Text(update, "clientId"));
            Assert.Equal("Ayşe", Text(update, "author"));
            Assert.Equal(JsonValueKind.Array, update.GetProperty("changes").ValueKind);
            Assert.Equal("abcd", TextChange.Apply("abc", update.GetProperty("changes").GetRawText()));
        }

        await bystander.NothingElse();
        Assert.Equal(new DocState(1, "abcd"), Docs.Read(_file));
        Assert.Equal("Ayşe", _app.Sql("SELECT author FROM updates"));
    }

    [Fact]
    public async Task Push_on_an_old_version_is_answered_with_stale_to_the_sender_only()
    {
        var reader = await JoinAndOpen("Ali");
        var sender = await JoinAndOpen("Ayşe");
        await sender.Send(Push(_file, 0, """[3,[0,"d"]]"""));
        await sender.Expect("updates");
        await reader.Expect("updates");

        await sender.Send(Push(_file, 0, """[3,[0,"d"]]"""));

        Assert.Equal(_file, Text(await sender.Expect("stale"), "item"));
        await reader.NothingElse();
        Assert.Equal(new DocState(1, "abcd"), Docs.Read(_file));
    }

    [Theory]
    [InlineData(0, """[2,[0,"d"]]""")]
    [InlineData(0, "5")]
    [InlineData(1, """[3,[0,"d"]]""")]
    public async Task Push_that_cannot_be_applied_is_rejected_with_a_message(long version, string changes)
    {
        var peer = await JoinAndOpen("Ayşe");

        await peer.Send(Push(_file, version, changes));

        var rejected = await peer.Expect("rejected");
        Assert.Equal(_file, Text(rejected, "item"));
        Assert.Equal(Refused, Text(rejected, "message"));
        Assert.Equal(new DocState(0, "abc"), Docs.Read(_file));
    }

    [Fact]
    public async Task Push_without_updates_is_rejected()
    {
        var peer = await JoinAndOpen("Ayşe");

        await peer.Send(Push(_file, 0));

        Assert.Equal(Refused, Text(await peer.Expect("rejected"), "message"));
    }

    [Fact]
    public async Task Change_made_by_the_server_reaches_those_who_have_the_file_open()
    {
        var peer = await JoinAndOpen("Ayşe");

        Docs.Edit(_file, "Claude (Ali)", _ => new TextEdit(0, 1, "A"));

        var message = await peer.Expect("updates");
        Assert.Equal("server", Text(Assert.Single(Updates(message)), "clientId"));
    }

    [Fact]
    public async Task Opening_while_another_types_misses_and_doubles_nothing()
    {
        const int count = 100;
        var writer = await JoinAndOpen("Ayşe");
        var reader = await Join("Ali");

        async Task Write()
        {
            for (var i = 0; i < count; i++)
            {
                await writer.Send(Push(_file, i, Change.Insert(3 + i, "x", 3 + i)));
                await writer.Expect("updates");
                if (i == 20)
                {
                    await reader.Send(new { type = "open", item = _file });
                }
            }
        }

        await Write();

        var document = await reader.Expect("doc");
        var version = Number(document, "version");
        var text = Text(document, "text");
        while (version < count)
        {
            var message = await reader.Expect("updates");
            Assert.Equal(version, Number(message, "from"));
            foreach (var update in Updates(message))
            {
                text = TextChange.Apply(text, update.GetProperty("changes").GetRawText());
                version++;
            }
        }

        Assert.Equal("abc" + new string('x', count), text);
    }

    // Tree, sign-out and stop

    [Fact]
    public async Task Change_of_the_tree_reaches_everyone_in_the_project()
    {
        var here = await Join("Ayşe");
        var elsewhere = await Join("Ali", Store.CreateProject("Other").Id);

        Store.CreateText(_project, "new.tex", "");

        var tree = await here.Expect("tree");
        Assert.Contains("new.tex", tree.GetProperty("items").EnumerateArray().Select(item => Text(item, "path")));
        await elsewhere.NothingElse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Whoever_has_a_file_open_that_is_gone_gets_closed(bool wholeProject)
    {
        var peer = await JoinAndOpen("Ayşe");

        if (wholeProject)
        {
            Store.DeleteProject(_project);
        }
        else
        {
            Store.Delete(_file);
        }

        var types = new List<string>();
        while (!types.Contains("closed"))
        {
            var message = await peer.Next();
            Assert.True(message is not null, "The socket must stay open until closed is sent.");
            types.Add(Text(message.Value, "type"));
            if (types[^1] == "closed")
            {
                Assert.Equal(_file, Text(message.Value, "item"));
            }
        }

        if (!wholeProject)
        {
            if (!types.Contains("tree"))
            {
                await peer.Expect("tree");
            }

            await peer.Send(Push(_file, 0, """[3,[0,"d"]]"""));
            Assert.Equal(_file, Text(await peer.Expect("closed"), "item"));
        }
    }

    [Fact]
    public async Task Changing_the_password_closes_all_sockets()
    {
        var first = await JoinAndOpen("Ayşe");
        var second = await Join("Ali");

        var response = await _app.NoCookies().SendWithCookie(
            HttpMethod.Post, "/api/password", _token, new { current = _app.Password, next = TestApp.Secret() });

        response.EnsureSuccessStatusCode();
        await first.Closed();
        await second.Closed();
    }

    [Fact]
    public async Task Stopping_the_app_closes_all_sockets_within_5_seconds()
    {
        var first = await JoinAndOpen("Ayşe");
        var second = await Join("Ali");
        var started = DateTime.UtcNow;

        _app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        await first.Closed();
        await second.Closed();
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "The sockets were closed too late.");
    }

    [Fact]
    public async Task Confirmed_text_is_there_after_a_restart_and_in_every_download()
    {
        var peer = await JoinAndOpen("Ayşe");
        await peer.Send(Push(_file, 0, """[3,[0,"d"]]"""));
        await peer.Expect("updates");

        using var restarted = new TestApp(_app);
        var client = restarted.LoggedInClient();
        var text = await (await client.GetAsync($"/api/items/{_file}/text")).Json();
        var content = await client.GetStringAsync($"/api/items/{_file}/content");
        using var zip = new ZipArchive(
            new MemoryStream(await client.GetByteArrayAsync($"/api/projects/{_project}/zip")));
        using var entry = new StreamReader(zip.GetEntry("a.tex")!.Open());

        Assert.Equal("abcd", Text(text, "text"));
        Assert.Equal("abcd", content);
        Assert.Equal("abcd", await entry.ReadToEndAsync());
    }

    // A slow browser

    private sealed class FakeSocket(bool stuck) : WebSocket
    {
        private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebSocketState _state = WebSocketState.Open;
        private int _receives;

        public ConcurrentQueue<string> Sent { get; } = new();

        /// <summary>True once the hello has been handled and the next message is awaited.</summary>
        public bool Joined => Volatile.Read(ref _receives) >= 2;

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => _state;

        public override string? SubProtocol => null;

        public void Hello(string name) => _incoming.Writer.TryWrite($$"""{"type":"hello","name":"{{name}}"}""");

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _receives);
            try
            {
                var bytes = Encoding.UTF8.GetBytes(await _incoming.Reader.ReadAsync(cancellationToken));
                bytes.CopyTo(buffer.AsSpan());
                return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
            }
            catch (ChannelClosedException)
            {
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            }
        }

        public override async Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            if (stuck)
            {
                await _ended.Task.WaitAsync(cancellationToken);
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            }

            Sent.Enqueue(Encoding.UTF8.GetString(buffer));
        }

        public override void Abort() => End(WebSocketState.Aborted);

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            End(WebSocketState.Closed);
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            End(WebSocketState.Closed);
            return Task.CompletedTask;
        }

        public override void Dispose() => End(WebSocketState.Closed);

        private void End(WebSocketState state)
        {
            _state = state;
            _incoming.Writer.TryComplete();
            _ended.TrySetResult();
        }
    }

    private static async Task Until(Func<bool> condition, string failure)
    {
        var end = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, failure);
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task Browser_that_does_not_read_is_closed_and_holds_up_nobody()
    {
        var hub = _app.Services.GetRequiredService<LiveHub>();
        using var stop = new CancellationTokenSource();
        using var slow = new FakeSocket(stuck: true);
        using var fast = new FakeSocket(stuck: false);
        slow.Hello("Slow");
        fast.Hello("Fast");
        var slowTask = Task.Run(() => hub.Handle(slow, _project, stop.Token));
        var fastTask = Task.Run(() => hub.Handle(fast, _project, stop.Token));
        await Until(() => slow.Joined && fast.Joined, "Handle did not read the hello.");
        int Arrived() => fast.Sent.Count(message => !IsPeople(JsonDocument.Parse(message).RootElement));
        await Until(() => Arrived() == 2, "welcome and tree did not arrive.");

        for (var batch = 1; batch <= 15; batch++)
        {
            for (var i = 0; i < 100; i++)
            {
                hub.Broadcast(_project, new { type = "test" });
            }

            var expected = 2 + (batch * 100);
            await Until(() => Arrived() == expected, "The browser that reads did not get every message.");
        }

        var first = await Task.WhenAny(slowTask, Task.Delay(Patience));
        Assert.True(first == slowTask, "The connection with a full queue was not closed.");
        Assert.False(fastTask.IsCompleted, "The browser that reads must stay connected.");
        await stop.CancelAsync();
    }

    // Changes of their own in the history

    /// <summary>Puts "x" at the end of the file and gives the answer of the server.</summary>
    private async Task<JsonElement> Type(Peer peer, bool? separate = null, long? version = null)
    {
        var state = Docs.Read(_file);
        var message = new Dictionary<string, object>
        {
            ["type"] = "push",
            ["item"] = _file,
            ["version"] = version ?? state.Version,
            ["updates"] = new[]
            {
                new { clientId = "c1", changes = new object[] { state.Text.Length, new object[] { 0, "x" } } },
            },
        };
        if (separate is bool value)
        {
            message["separate"] = value;
        }

        await peer.Send(message);
        return (await peer.Next())!.Value;
    }

    /// <summary>The revisions of the file as "from-to", oldest first.</summary>
    private List<string> Revisions() => _app.Services.GetRequiredService<History>().List(_file, null, 50)
        .Reverse()
        .Select(one => $"{one.FromVersion}-{one.ToVersion}")
        .ToList();

    [Fact]
    public async Task Separate_push_has_its_own_revision_and_typing_after_it_starts_another()
    {
        var peer = await JoinAndOpen("Ayşe");

        await Type(peer);
        await Type(peer, separate: true);
        await Type(peer);
        await Type(peer);

        Assert.Equal(["0-1", "1-2", "2-4"], Revisions());
    }

    [Fact]
    public async Task Separate_push_without_an_earlier_change_is_followed_by_a_new_revision()
    {
        var peer = await JoinAndOpen("Ayşe");

        await Type(peer, separate: true);
        await Type(peer);

        Assert.Equal(["0-1", "1-2"], Revisions());
    }

    [Fact]
    public async Task Two_separate_pushes_are_two_revisions()
    {
        var peer = await JoinAndOpen("Ayşe");

        await Type(peer, separate: true);
        await Type(peer, separate: true);

        Assert.Equal(["0-1", "1-2"], Revisions());
    }

    [Fact]
    public async Task Separate_push_that_is_sent_again_makes_no_second_revision()
    {
        var peer = await JoinAndOpen("Ayşe");
        await Type(peer);
        await Type(peer, separate: true);

        var answer = await Type(peer, separate: true, version: 1);

        Assert.Equal("stale", Text(answer, "type"));
        Assert.Equal(["0-1", "1-2"], Revisions());
    }

    [Fact]
    public async Task Push_marked_as_not_separate_extends_the_revision()
    {
        var peer = await JoinAndOpen("Ayşe");

        await Type(peer);
        await Type(peer, separate: false);

        Assert.Equal(["0-2"], Revisions());
    }

    [Theory]
    [InlineData("\"true\"")]
    [InlineData("1")]
    [InlineData("null")]
    public async Task Push_with_a_separate_that_is_no_boolean_is_wrong_input(string value)
    {
        var peer = await JoinAndOpen("Ayşe");

        await peer.SendRaw(
            $$"""{"type":"push","item":"{{_file}}","version":0,"separate":{{value}},"updates":[{"clientId":"c1","changes":[3,[0,"x"]]}]}""");

        Assert.Equal(WrongInput, await peer.Closed());
        Assert.Equal("abc", Docs.Read(_file).Text);
    }

    // A password change while a connection is opened

    /// <summary>Runs the action just before the app accepts a WebSocket, after it has checked the request.</summary>
    private sealed class BeforeAccept(Action<IServiceProvider> action) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, following) =>
            {
                if (context.Features.Get<IHttpWebSocketFeature>() is IHttpWebSocketFeature feature)
                {
                    context.Features.Set<IHttpWebSocketFeature>(
                        new Feature(feature, () => action(context.RequestServices)));
                }

                await following(context);
            });
            next(app);
        };

        private sealed class Feature(IHttpWebSocketFeature inner, Action before) : IHttpWebSocketFeature
        {
            public bool IsWebSocketRequest => inner.IsWebSocketRequest;

            public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
            {
                before();
                return inner.AcceptAsync(context);
            }
        }
    }

    [Fact]
    public async Task Connection_that_is_opened_while_everybody_is_signed_out_is_closed()
    {
        string? error = "The password was not changed.";
        var racing = _app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IStartupFilter>(new BeforeAccept(provider => error = provider
                .GetRequiredService<Auth>().ChangePassword(_app.Password, TestApp.Secret(), _token).Error))));
        var sockets = racing.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request =>
        {
            request.Headers.Origin = "http://localhost";
            request.Headers.Cookie = $"{Auth.CookieName}={_token}";
        };
        using var timeout = new CancellationTokenSource(Patience);
        var peer = new Peer(await sockets.ConnectAsync(new Uri($"ws://localhost/ws?project={_project}"), timeout.Token));
        _peers.Add(peer);
        Assert.Null(error);

        try
        {
            await peer.Send(new { type = "hello", name = "Ayşe" });
        }
        catch (Exception closed) when (closed is WebSocketException or IOException)
        {
            return; // already gone
        }

        var answer = await peer.Next();

        Assert.True(answer is null, $"A signed-out connection was answered: {answer?.GetRawText()}");
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, peer.Socket.CloseStatus);
    }

    // Silent connections

    private static async Task ClosedByTheServer(Peer peer)
    {
        try
        {
            await peer.Closed();
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("The server did not close a connection that was silent for 150 seconds.");
        }
    }

    [Fact]
    public async Task Connection_that_sends_nothing_for_150_seconds_is_closed()
    {
        var peer = await Join("Ayşe");
        await peer.NothingElse();

        _app.Clock.Advance(TimeSpan.FromSeconds(151));

        await ClosedByTheServer(peer);
    }

    [Fact]
    public async Task Connection_of_a_hidden_tab_that_is_silent_for_149_seconds_stays_open()
    {
        var peer = await Join("Ayşe");
        await peer.NothingElse();

        _app.Clock.Advance(TimeSpan.FromSeconds(149));

        await peer.NothingElse();
    }

    [Fact]
    public async Task Connection_that_never_says_hello_is_closed_too()
    {
        var peer = await Connect();
        var closed = ClosedByTheServer(peer);

        // The server may still be setting the connection up, so time goes on until it closes.
        for (var i = 0; i < 20 && !closed.IsCompleted; i++)
        {
            _app.Clock.Advance(TimeSpan.FromSeconds(151));
            await Task.WhenAny(closed, Task.Delay(200));
        }

        await closed;
    }

    [Fact]
    public async Task Every_message_gives_a_connection_another_150_seconds()
    {
        var peer = await Join("Ayşe");
        await peer.NothingElse();

        for (var i = 0; i < 3; i++)
        {
            _app.Clock.Advance(TimeSpan.FromSeconds(149));
            await peer.NothingElse();
        }
    }

    [Fact]
    public async Task Name_of_a_silent_connection_is_free_again()
    {
        var silent = await Join("Ayşe");
        await silent.NothingElse();
        var other = await Join("Ali");
        _app.Clock.Advance(TimeSpan.FromSeconds(75));
        await other.NothingElse();
        _app.Clock.Advance(TimeSpan.FromSeconds(76));
        await ClosedByTheServer(silent);
        var hub = _app.Services.GetRequiredService<LiveHub>();
        await Until(() => hub.People(_project).Count == 1, "The silent connection is still listed.");

        var back = await Connect();
        await back.Send(new { type = "hello", name = "Ayşe" });

        Assert.Equal("Ayşe", Text(await back.Expect("welcome"), "name"));
    }

    // Signing out ends the open connections

    /// <summary>Fails unless the server closes with PolicyViolation and sends nothing before that.</summary>
    private static async Task ClosedForSignOut(Peer peer)
    {
        try
        {
            var message = await peer.Next();
            Assert.True(message is null, $"An ended session still got {message?.GetRawText()}");
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("The connection of the ended session was not closed.");
        }

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, peer.Socket.CloseStatus);
    }

    private async Task SignOut() =>
        (await _app.NoCookies().SendWithCookie(HttpMethod.Post, "/api/logout", _token)).EnsureSuccessStatusCode();

    private string Hash => Auth.HashToken(_token);

    private object Message(string type) => type switch
    {
        "ping" => new { type = "ping" },
        "open" => new { type = "open", item = _file },
        _ => Push(_file, 0, """[3,[0,"x"]]"""),
    };

    [Fact]
    public async Task Signing_out_closes_both_tabs_of_that_session_at_once()
    {
        var first = await JoinAndOpen("Ayşe");
        var second = await Join("Ali");

        await SignOut();

        await ClosedForSignOut(first);
        await ClosedForSignOut(second);
    }

    [Fact]
    public async Task Signing_out_leaves_other_sessions_connected()
    {
        var token = (await _app.NoCookies().Login(_app.Password)).Token();
        var leaving = await Join("Ayşe");
        var staying = await Connect(token: token);
        await staying.Send(new { type = "hello", name = "Ali" });
        await staying.Expect("welcome");
        await staying.Expect("tree");
        await staying.Send(new { type = "open", item = _file });
        await staying.Expect("doc");

        await SignOut();

        await ClosedForSignOut(leaving);
        await staying.NothingElse();
        await staying.Send(Message("push"));
        await staying.Expect("updates");
        Assert.Equal("abcx", Docs.Read(_file).Text);
    }

    [Theory]
    [InlineData("sign-out", "ping")]
    [InlineData("sign-out", "open")]
    [InlineData("sign-out", "push")]
    [InlineData("password change", "ping")]
    [InlineData("password change", "push")]
    [InlineData("expiry", "ping")]
    [InlineData("expiry", "open")]
    [InlineData("expiry", "push")]
    public async Task Session_ended_without_an_event_closes_at_the_next_message(string end, string next)
    {
        var peer = await JoinAndOpen("Ayşe");

        // Straight into the database, as another process does it.
        _app.Sql(end switch
        {
            "sign-out" => $"DELETE FROM sessions WHERE hash = '{Hash}'",
            "password change" => $"UPDATE sessions SET ended_at = {_app.Now()} WHERE hash = '{Hash}'",
            _ => $"UPDATE sessions SET used_at = {_app.Now() - (long)TimeSpan.FromDays(91).TotalMilliseconds}",
        });
        await peer.Send(Message(next));

        await ClosedForSignOut(peer);
        Assert.Equal("abc", Docs.Read(_file).Text);
    }

    [Theory]
    [InlineData("ping")]
    [InlineData("open")]
    [InlineData("push")]
    public async Task Messages_of_a_connection_do_not_use_up_the_renewal_of_the_cookie(string type)
    {
        var peer = await JoinAndOpen("Ayşe");
        _app.Sql($"UPDATE sessions SET used_at = {_app.Now() - (long)TimeSpan.FromDays(2).TotalMilliseconds}");

        await peer.Send(Message(type));
        Assert.NotNull(await peer.Next());

        var response = await _app.NoCookies().SendWithCookie(HttpMethod.Get, "/api/session", _token);
        Assert.True(
            response.SessionCookie() is not null,
            "The next request must still send the cookie again: a WebSocket message must not write used_at.");
    }

    [Fact]
    public async Task Nothing_is_stored_after_a_sign_out_that_arrives_among_pushes()
    {
        var peer = await JoinAndOpen("Ayşe");
        var auth = _app.Services.GetRequiredService<Auth>();
        var sending = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < 300; i++)
                {
                    await peer.Send(Push(_file, i, $$"""[{{3 + i}},[0,"x"]]"""));
                }
            }
            catch (Exception closed) when (closed is WebSocketException or IOException or OperationCanceledException
                or ObjectDisposedException or InvalidOperationException)
            {
                // The server has closed in the meantime.
            }
        });
        await Until(() => Docs.Read(_file).Version >= 5, "The pushes were not stored.");

        auth.Logout(_token);
        var stored = Docs.Read(_file).Version;

        try
        {
            Assert.Equal(WebSocketCloseStatus.PolicyViolation, await peer.Closed());
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("The connection was not closed after the sign-out.");
        }

        await sending;
        Assert.Equal(stored, Docs.Read(_file).Version);
    }
}
