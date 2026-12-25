using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace Ltx;

/// <summary>Someone in a project: a browser, or a Claude that has just worked there.</summary>
public sealed record Person(string Connection, string Name, int Color, string? Item, bool Claude);

/// <summary>The WebSocket connections of the browsers and what is sent to them.</summary>
public sealed class LiveHub
{
    private const int LongestMessage = 4 * 1024 * 1024;
    private const int LongestQueue = 1000;
    private const int Colors = 8; // --person-0 … --person-7 in app.css
    private const WebSocketCloseStatus WrongInput = (WebSocketCloseStatus)4000;

    // Time for the last messages and the closing; after it the connection is cut.
    private static readonly TimeSpan ClosingTime = TimeSpan.FromSeconds(3);

    // A browser pings every 20 seconds, but in a hidden tab its timers are slowed down to one
    // per minute. One that is silent for this long is gone.
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(150);

    // How long Claude is listed after its last call.
    private static readonly TimeSpan ClaudeStays = TimeSpan.FromSeconds(60);

    private readonly LiveDocs _docs;
    private readonly Auth _auth;
    private readonly ProjectStore _store;
    private readonly IHostApplicationLifetime _life;
    private readonly TimeProvider _clock;
    private readonly IServiceProvider _services;

    // Guards the set, the names, the open files, the cursors and the Claudes. A list of people is
    // made and queued inside it, so that an older one never follows a newer one.
    private readonly Lock _gate = new();
    private readonly Lock _trees = new(); // so that an older tree never follows a newer one
    private readonly HashSet<Connection> _connections = [];
    private readonly Dictionary<(string ProjectId, string Name), ClaudePerson> _claudes = [];

    public LiveHub(
        LiveDocs docs, ProjectStore store, Auth auth, IHostApplicationLifetime life, TimeProvider clock,
        IServiceProvider services)
    {
        _services = services; // Builder broadcasts through this hub, so it is asked for only when needed
        _docs = docs;
        _auth = auth;
        _store = store;
        _life = life;
        _clock = clock;
        docs.Changed += SendChange;
        store.TreeChanged += SendTree;
        auth.AllSignedOut += () => CloseAll(WebSocketCloseStatus.PolicyViolation);
        auth.SignedOut += CloseSignedOut;
        life.ApplicationStopping.Register(() => CloseAll(WebSocketCloseStatus.EndpointUnavailable));
    }

    /// <summary>signedIn says whether the session of the browser is still valid.</summary>
    public async Task Handle(
        WebSocket socket, string projectId, CancellationToken stop, Func<bool>? signedIn = null)
    {
        using var connection = new Connection(socket, projectId, signedIn);
        lock (_gate)
        {
            _connections.Add(connection);
        }

        connection.Silence = _clock.CreateTimer(
            _ => connection.Close(WebSocketCloseStatus.NormalClosure), null, SilenceLimit, Timeout.InfiniteTimeSpan);

        using var registration = stop.Register(connection.Abort);
        var sending = connection.SendQueued();
        try
        {
            if (_life.ApplicationStopping.IsCancellationRequested)
            {
                connection.Close(WebSocketCloseStatus.EndpointUnavailable);
            }

            // Everybody may have been signed out before the connection was registered here.
            if (!connection.SignedIn())
            {
                connection.Close(WebSocketCloseStatus.PolicyViolation);
            }

            await ReceiveMessages(connection);
        }
        catch (Exception error) when (error is WebSocketException or IOException or OperationCanceledException
            or ObjectDisposedException)
        {
            // The connection is gone.
        }
        finally
        {
            lock (_gate)
            {
                _connections.Remove(connection);
                if (connection.Name is not null)
                {
                    SendPeople(connection.ProjectId);
                }
            }

            connection.Close(WebSocketCloseStatus.NormalClosure);
            await sending;
        }
    }

    public void Broadcast(string projectId, object message)
    {
        var data = Serialize(message);
        foreach (var connection in Joined(projectId))
        {
            connection.Send(data);
        }
    }

    /// <summary>
    /// Lists Claude with the file it works on for a while, and shows its cursor there.
    /// The name is that of the owner of the key.
    /// </summary>
    public void ShowClaude(string projectId, string name, string itemId, int position, long version)
    {
        var item = IsOwnText(projectId, itemId) ? itemId : null;
        ClaudePerson? claude;
        lock (_gate)
        {
            if (!_claudes.TryGetValue((projectId, name), out claude))
            {
                claude = new ClaudePerson(name, FreeColor(projectId));
                _claudes.Add((projectId, name), claude);
            }

            claude.Item = item;
            if (claude.Cursor?.Item != item)
            {
                claude.Cursor = null;
            }

            // A new timer for each call: one that has already fired finds that it is outdated.
            claude.Timer?.Dispose();
            var call = new object();
            claude.Call = call;
            claude.Timer = _clock.CreateTimer(
                _ => ForgetClaude(projectId, name, call), null, ClaudeStays, Timeout.InfiniteTimeSpan);
            SendPeople(projectId);
        }

        if (item is null)
        {
            return;
        }

        // Deleted in the meantime: the tree may have been sent before Claude was listed with the file.
        if (!IsOwnText(projectId, item))
        {
            lock (_gate)
            {
                if (_claudes.GetValueOrDefault((projectId, name)) == claude && claude.Item == item)
                {
                    claude.Item = null;
                    claude.Cursor = null;
                    SendPeople(projectId);
                }
            }

            return;
        }

        var cursor = new CursorPlace(item, version, position, position);
        LookAt(item, state =>
        {
            lock (_gate)
            {
                if (_claudes.GetValueOrDefault((projectId, name)) == claude && claude.Item == item
                    && Fits(cursor, state))
                {
                    claude.Cursor = cursor;
                    PassOn(null, claude.Id, cursor);
                }
            }
        });
    }

    /// <summary>The browsers and Claudes in a project, ordered by name.</summary>
    public IReadOnlyList<Person> People(string projectId)
    {
        lock (_gate)
        {
            return Joined(projectId)
                .Select(one => new Person(one.Id, one.Name!, one.Color, one.Listed, false))
                .Concat(_claudes
                    .Where(one => one.Key.ProjectId == projectId)
                    .Select(one => one.Value)
                    .Select(one => new Person(one.Id, $"Claude ({one.Name})", one.Color, one.Item, true)))
                .OrderBy(one => one.Name, StringComparer.InvariantCultureIgnoreCase)
                .ThenBy(one => one.Connection, StringComparer.Ordinal)
                .ToList();
        }
    }

    private void ForgetClaude(string projectId, string name, object call)
    {
        lock (_gate)
        {
            if (_claudes.TryGetValue((projectId, name), out var claude) && claude.Call == call)
            {
                claude.Timer?.Dispose();
                _claudes.Remove((projectId, name));
                SendPeople(projectId);
            }
        }
    }

    private static byte[] Serialize(object message) =>
        JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web);

    private static void Send(Connection connection, object message) => connection.Send(Serialize(message));

    private static object Updates(string itemId, long from, IReadOnlyList<Update> updates) => new
    {
        type = "updates",
        item = itemId,
        from,
        updates = updates.Select(one => new
        {
            clientId = one.ClientId,
            author = one.Author,
            changes = JsonSerializer.Deserialize<JsonElement>(one.Changes),
        }).ToList(),
    };

    private static void SendClosed(Connection connection, string itemId) =>
        Send(connection, new { type = "closed", item = itemId });

    private static void SendRejected(Connection connection, string itemId) =>
        Send(connection, new { type = "rejected", item = itemId, message = "This change could not be saved." });

    private static object CursorMessage(string connectionId, CursorPlace cursor) => new
    {
        type = "cursor",
        connection = connectionId,
        item = cursor.Item,
        version = cursor.Version,
        anchor = cursor.Anchor,
        head = cursor.Head,
    };

    private static bool Fits(CursorPlace cursor, DocState state) =>
        cursor.Version == state.Version
        && cursor.Anchor >= 0 && cursor.Anchor <= state.Text.Length
        && cursor.Head >= 0 && cursor.Head <= state.Text.Length;

    // Inside _gate.
    private void PassOn(Connection? sender, string senderId, CursorPlace cursor)
    {
        var data = Serialize(CursorMessage(senderId, cursor));
        foreach (var reader in _connections.Where(one => one != sender && one.Item == cursor.Item))
        {
            reader.Send(data);
        }
    }

    // Inside the lock of the file and _gate: the cursors of the others that fit this text.
    private void SendCursors(Connection reader, string itemId, DocState state)
    {
        var known = _connections
            .Where(one => one != reader)
            .Select(one => (one.Id, one.Cursor))
            .Concat(_claudes
                .Where(one => one.Key.ProjectId == reader.ProjectId)
                .Select(one => (one.Value.Id, one.Value.Cursor)));
        foreach (var (id, cursor) in known)
        {
            if (cursor is not null && cursor.Item == itemId && Fits(cursor, state))
            {
                Send(reader, CursorMessage(id, cursor));
            }
        }
    }

    private void LookAt(string itemId, Action<DocState> look)
    {
        try
        {
            _docs.Look(itemId, look);
        }
        catch (StoreException)
        {
            // Deleted in the meantime: there is nothing to point at.
        }
    }

    private void SendPeople(string projectId)
    {
        lock (_gate)
        {
            var joined = Joined(projectId);
            if (joined.Count == 0)
            {
                return;
            }

            var data = Serialize(new { type = "people", people = People(projectId) });
            foreach (var connection in joined)
            {
                connection.Send(data);
            }
        }
    }

    /// <summary>The colour that the fewest in the project use, the lowest of those. Inside _gate.</summary>
    private int FreeColor(string projectId)
    {
        var uses = new int[Colors];
        foreach (var connection in Joined(projectId))
        {
            uses[connection.Color]++;
        }

        foreach (var claude in _claudes.Where(one => one.Key.ProjectId == projectId))
        {
            uses[claude.Value.Color]++;
        }

        return Array.IndexOf(uses, uses.Min());
    }

    private List<Connection> Joined(string projectId)
    {
        lock (_gate)
        {
            return _connections.Where(one => one.Name is not null && one.ProjectId == projectId).ToList();
        }
    }

    // Runs inside the lock of the file, so it only queues.
    private void SendChange(DocChanged changed)
    {
        List<Connection> readers;
        lock (_gate)
        {
            readers = _connections.Where(one => one.Item == changed.ItemId).ToList();
        }

        if (readers.Count == 0)
        {
            return;
        }

        var data = Serialize(Updates(changed.ItemId, changed.FromVersion, changed.Updates));
        foreach (var reader in readers)
        {
            reader.Send(data);
        }
    }

    private void SendTree(string projectId)
    {
        lock (_trees)
        {
            var connections = Joined(projectId);
            lock (_gate)
            {
                if (connections.Count == 0 && !_claudes.Keys.Any(key => key.ProjectId == projectId))
                {
                    return;
                }
            }

            var changed = false;
            var (tree, files) = Tree(projectId);
            foreach (var connection in connections)
            {
                string? gone = null;
                lock (_gate)
                {
                    if (connection.Item is string item && !files.Contains(item))
                    {
                        gone = item;
                        connection.Item = null;
                    }

                    if (connection.Listed is string listed && !files.Contains(listed))
                    {
                        connection.Listed = null;
                        changed = true;
                    }

                    if (connection.Cursor is CursorPlace cursor && !files.Contains(cursor.Item))
                    {
                        connection.Cursor = null;
                    }
                }

                // closed goes first, so that the page knows before the file leaves its tree.
                if (gone is not null)
                {
                    SendClosed(connection, gone);
                }

                if (tree is not null)
                {
                    connection.Send(tree);
                }
            }

            lock (_gate)
            {
                foreach (var (key, claude) in _claudes)
                {
                    if (key.ProjectId == projectId && claude.Item is string item && !files.Contains(item))
                    {
                        claude.Item = null;
                        claude.Cursor = null;
                        changed = true;
                    }
                }

                if (changed)
                {
                    SendPeople(projectId);
                }
            }
        }
    }

    /// <summary>The tree message and the text files in it. No message for a deleted project.</summary>
    private (byte[]? Message, HashSet<string> Files) Tree(string projectId)
    {
        try
        {
            var project = _store.GetProject(projectId);
            var items = _store.Items(projectId);
            return (
                Serialize(new { type = "tree", project, items }),
                items.Where(item => item.Kind == "text").Select(item => item.Id).ToHashSet(StringComparer.Ordinal));
        }
        catch (StoreException error) when (error.Code == "not_found")
        {
            return (null, []);
        }
    }

    private void CloseAll(WebSocketCloseStatus status)
    {
        foreach (var connection in All())
        {
            connection.Close(status);
        }
    }

    // Asking reads the database, so it happens outside _gate.
    private void CloseSignedOut()
    {
        foreach (var connection in All())
        {
            if (!connection.SignedIn())
            {
                connection.Close(WebSocketCloseStatus.PolicyViolation);
            }
        }
    }

    private List<Connection> All()
    {
        lock (_gate)
        {
            return [.. _connections];
        }
    }

    // Goes on reading while the connection closes, so that the closing of the browser arrives.
    private async Task ReceiveMessages(Connection connection)
    {
        var piece = new byte[65536];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await connection.Socket.ReceiveAsync(new ArraySegment<byte>(piece), connection.Stop);
            if (part.MessageType == WebSocketMessageType.Close)
            {
                return;
            }

            connection.Silence?.Change(SilenceLimit, Timeout.InfiniteTimeSpan);
            if (connection.Closing)
            {
                continue;
            }

            if (part.MessageType != WebSocketMessageType.Text || message.Length + part.Count > LongestMessage)
            {
                connection.Close(WrongInput);
                continue;
            }

            message.Write(piece, 0, part.Count);
            if (!part.EndOfMessage)
            {
                continue;
            }

            if (!Read(connection, message.GetBuffer().AsMemory(0, (int)message.Length)))
            {
                connection.Close(WrongInput);
            }

            message.SetLength(0);
        }
    }

    /// <summary>False if the message is wrong.</summary>
    private bool Read(Connection connection, ReadOnlyMemory<byte> data)
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            var message = document.RootElement;
            if (message.ValueKind != JsonValueKind.Object || Text(message, "type") is not string type)
            {
                return false;
            }

            if (connection.Name is null)
            {
                return type == "hello" && Join(connection, Text(message, "name"));
            }

            // A push is checked in Push, together with the storing of its text.
            if (type is "ping" or "open" && !connection.SignedIn())
            {
                connection.Close(WebSocketCloseStatus.PolicyViolation);
                return true;
            }

            switch (type)
            {
                case "ping":
                    Send(connection, new { type = "pong" });
                    return true;
                case "open":
                    return Open(connection, message);
                case "push":
                    return Push(connection, message);
                case "cursor":
                    return MoveCursor(connection, message);
                default:
                    return false;
            }
        }
        catch (JsonException)
        {
            return false; // broken JSON, or a text with half of a surrogate pair
        }
    }

    private static string? Text(JsonElement message, string name) =>
        Field(message, name, out var value) && value.ValueKind == JsonValueKind.String
            ? Decode(value.GetString)
            : null;

    private static bool Field(JsonElement message, string name, out JsonElement value)
    {
        var found = default(JsonElement);
        var has = Decode(() => message.TryGetProperty(name, out found));
        value = found;
        return has;
    }

    /// <summary>Half of a surrogate pair is wrong input; elsewhere such an error is a fault.</summary>
    private static T Decode<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (InvalidOperationException error)
        {
            throw new JsonException("A text cannot be decoded.", error);
        }
    }

    private static bool Version(JsonElement value, out long version)
    {
        version = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out version) && version >= 0;
    }

    private static bool Number(JsonElement message, string name, out long number)
    {
        number = 0;
        return Field(message, name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out number);
    }

    private bool Join(Connection connection, string? given)
    {
        var name = given?.Trim();
        if (name is null || name.EnumerateRunes().Count() is 0 or > 40 || name.Any(char.IsControl))
        {
            return false;
        }

        lock (_trees)
        {
            var (tree, _) = Tree(connection.ProjectId);
            if (tree is null)
            {
                return false;
            }

            lock (_gate)
            {
                var used = _connections
                    .Where(one => one.ProjectId == connection.ProjectId)
                    .Select(one => one.Name)
                    .ToHashSet(StringComparer.Ordinal);
                var free = name;
                for (var number = 2; used.Contains(free); number++)
                {
                    free = string.Create(CultureInfo.InvariantCulture, $"{name} {number}");
                }

                Send(connection, new { type = "welcome", connection = connection.Id, name = free });
                connection.Send(tree);
                connection.Color = FreeColor(connection.ProjectId); // before it counts as joined
                connection.Name = free;
                SendPeople(connection.ProjectId);

                // Inside _gate, so that the end of a newer build is never sent before this one.
                if (_services.GetRequiredService<Builder>().Last(connection.ProjectId) is BuildResult last)
                {
                    Send(connection, new { type = "build", state = "done", result = last });
                }
            }
        }

        return true;
    }

    private bool Open(Connection connection, JsonElement message)
    {
        if (Text(message, "item") is not string itemId)
        {
            return false;
        }

        long? since = null;
        if (Field(message, "version", out var value))
        {
            if (!Version(value, out var version))
            {
                return false;
            }

            since = version;
        }

        Show(connection, itemId, since);
        Publish(connection);
        return true;
    }

    private void Show(Connection connection, string itemId, long? since)
    {
        lock (_gate)
        {
            connection.Item = null;
            if (connection.Cursor?.Item != itemId)
            {
                connection.Cursor = null;
            }
        }

        if (!IsOwnText(connection.ProjectId, itemId))
        {
            SendClosed(connection, itemId);
            return;
        }

        try
        {
            _docs.Open(itemId, since, (state, updates) =>
            {
                lock (_gate)
                {
                    connection.Item = itemId;
                    Send(connection, since is long from
                        ? Updates(itemId, from, updates)
                        : new { type = "doc", item = itemId, version = state.Version, text = state.Text });
                    SendCursors(connection, itemId, state);
                }
            });
        }
        catch (StoreException error) when (error.Code == "bad_request")
        {
            SendRejected(connection, itemId); // a version above the current one
            return;
        }
        catch (StoreException error) when (error.Code == "not_found")
        {
            SendClosed(connection, itemId);
            return;
        }

        // Deleted while it was opened: the tree may have been sent before the file was registered.
        if (!IsOwnText(connection.ProjectId, itemId))
        {
            SetItem(connection, null);
            SendClosed(connection, itemId);
        }
    }

    // Only the end of an open is told, so opening the same file again never lists it as closed.
    private void Publish(Connection connection)
    {
        lock (_gate)
        {
            if (connection.Cursor?.Item != connection.Item)
            {
                connection.Cursor = null;
            }

            if (connection.Listed != connection.Item)
            {
                connection.Listed = connection.Item;
                SendPeople(connection.ProjectId);
            }
        }
    }

    private bool MoveCursor(Connection connection, JsonElement message)
    {
        if (Text(message, "item") is not string itemId
            || !Number(message, "version", out var version)
            || !Number(message, "anchor", out var anchor)
            || !Number(message, "head", out var head))
        {
            return false;
        }

        lock (_gate)
        {
            if (connection.Item != itemId)
            {
                return true;
            }
        }

        var cursor = new CursorPlace(itemId, version, anchor, head);
        LookAt(itemId, state =>
        {
            lock (_gate)
            {
                if (connection.Item == itemId && connection.Cursor != cursor && Fits(cursor, state))
                {
                    connection.Cursor = cursor;
                    PassOn(connection, connection.Id, cursor);
                }
            }
        });
        return true;
    }

    private bool Push(Connection connection, JsonElement message)
    {
        if (Text(message, "item") is not string itemId
            || !Field(message, "version", out var value)
            || !Version(value, out var version)
            || !Field(message, "updates", out var list)
            || list.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var separate = false;
        if (Field(message, "separate", out var flag))
        {
            if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }

            separate = flag.ValueKind == JsonValueKind.True;
        }

        var updates = new List<Update>();
        foreach (var one in list.EnumerateArray())
        {
            if (one.ValueKind != JsonValueKind.Object
                || Text(one, "clientId") is not string clientId
                || !Field(one, "changes", out var changes))
            {
                return false;
            }

            updates.Add(new Update(clientId, connection.Name!, changes.GetRawText()));
        }

        var own = IsOwnText(connection.ProjectId, itemId);
        PushResult result;
        lock (_auth.SessionGate) // a sign-out comes before the check or after the storing
        {
            if (!connection.SignedIn())
            {
                connection.Close(WebSocketCloseStatus.PolicyViolation);
                return true;
            }

            result = own ? _docs.Push(itemId, version, updates, separate) : PushResult.Closed;
        }

        switch (result)
        {
            case PushResult.Stale:
                Send(connection, new { type = "stale", item = itemId });
                break;
            case PushResult.Rejected:
                SendRejected(connection, itemId);
                break;
            case PushResult.Closed:
                lock (_gate)
                {
                    if (connection.Item == itemId)
                    {
                        connection.Item = null;
                    }
                }

                SendClosed(connection, itemId);
                Publish(connection);
                break;
        }

        return true;
    }

    private bool IsOwnText(string projectId, string itemId)
    {
        try
        {
            var item = _store.Get(itemId);
            return item.ProjectId == projectId && item.Kind == "text";
        }
        catch (StoreException error) when (error.Code == "not_found")
        {
            return false;
        }
    }

    private void SetItem(Connection connection, string? itemId)
    {
        lock (_gate)
        {
            connection.Item = itemId;
        }
    }

    private sealed record CursorPlace(string Item, long Version, long Anchor, long Head);

    private sealed class ClaudePerson(string name, int color)
    {
        public string Name { get; } = name;

        public string Id { get; } = $"claude:{name}";

        public int Color { get; } = color;

        public string? Item { get; set; }

        public CursorPlace? Cursor { get; set; }

        public ITimer? Timer { get; set; }

        /// <summary>Stands for the last call; only its timer counts.</summary>
        public object? Call { get; set; }
    }

    /// <summary>One browser: its socket and the queue of what it still has to get.</summary>
    private sealed class Connection(WebSocket socket, string projectId, Func<bool>? signedIn) : IDisposable
    {
        private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(LongestQueue);
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _sync = new();
        private WebSocketCloseStatus _status = WebSocketCloseStatus.NormalClosure;
        private bool _disposed;
        private volatile bool _closing;

        public WebSocket Socket { get; } = socket;

        public string ProjectId { get; } = projectId;

        public string Id { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

        public string? Name { get; set; }

        /// <summary>The file whose changes and cursors this browser gets.</summary>
        public string? Item { get; set; }

        /// <summary>The open file as the list of people tells it.</summary>
        public string? Listed { get; set; }

        public CursorPlace? Cursor { get; set; }

        public int Color { get; set; }

        /// <summary>Closes the connection when nothing has arrived for too long.</summary>
        public ITimer? Silence { get; set; }

        public bool Closing => _closing;

        /// <summary>False once the session of the browser has ended.</summary>
        public bool SignedIn() => signedIn?.Invoke() != false;

        public CancellationToken Stop => _stop.Token;

        /// <summary>Never waits. A browser whose queue is full is cut off.</summary>
        public void Send(byte[] message)
        {
            lock (_sync)
            {
                if (!_closing && !_queue.Writer.TryWrite(message))
                {
                    Abort();
                }
            }
        }

        /// <summary>Closes after what is queued.</summary>
        public void Close(WebSocketCloseStatus status)
        {
            lock (_sync)
            {
                if (_closing || _disposed)
                {
                    return;
                }

                _closing = true;
                _status = status;
                _queue.Writer.TryComplete();
                _stop.CancelAfter(ClosingTime);
            }
        }

        public void Abort()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _closing = true;
                _queue.Writer.TryComplete();
                _ = _stop.CancelAsync(); // the callbacks must not run inside the lock of a file
            }
        }

        public async Task SendQueued()
        {
            try
            {
                await foreach (var message in _queue.Reader.ReadAllAsync(Stop))
                {
                    await Socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, Stop);
                }

                Stop.ThrowIfCancellationRequested();
                await Socket.CloseOutputAsync(_status, null, Stop);
            }
            catch (Exception error) when (error is WebSocketException or IOException or OperationCanceledException
                or ObjectDisposedException)
            {
                Socket.Abort();
                Abort();
            }
        }

        public void Dispose()
        {
            Silence?.Dispose();
            lock (_sync)
            {
                _disposed = true;
                _closing = true;
                _stop.Dispose();
            }
        }
    }
}
