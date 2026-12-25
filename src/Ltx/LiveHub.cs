using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace Ltx;

/// <summary>The WebSocket connections of the browsers and what is sent to them.</summary>
public sealed class LiveHub
{
    private const int LongestMessage = 4 * 1024 * 1024;
    private const int LongestQueue = 1000;
    private const WebSocketCloseStatus WrongInput = (WebSocketCloseStatus)4000;

    // Time for the last messages and the closing; after it the connection is cut.
    private static readonly TimeSpan ClosingTime = TimeSpan.FromSeconds(3);

    private readonly LiveDocs _docs;
    private readonly ProjectStore _store;
    private readonly IHostApplicationLifetime _life;
    private readonly Lock _gate = new(); // guards the set, the names and the open files
    private readonly Lock _trees = new(); // so that an older tree never follows a newer one
    private readonly HashSet<Connection> _connections = [];

    public LiveHub(LiveDocs docs, ProjectStore store, Auth auth, IHostApplicationLifetime life)
    {
        _docs = docs;
        _store = store;
        _life = life;
        docs.Changed += SendChange;
        store.TreeChanged += SendTree;
        auth.AllSignedOut += () => CloseAll(WebSocketCloseStatus.PolicyViolation);
        life.ApplicationStopping.Register(() => CloseAll(WebSocketCloseStatus.EndpointUnavailable));
    }

    public async Task Handle(WebSocket socket, string projectId, CancellationToken stop)
    {
        using var connection = new Connection(socket, projectId);
        lock (_gate)
        {
            _connections.Add(connection);
        }

        using var registration = stop.Register(connection.Abort);
        var sending = connection.SendQueued();
        try
        {
            if (_life.ApplicationStopping.IsCancellationRequested)
            {
                connection.Close(WebSocketCloseStatus.EndpointUnavailable);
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
            if (connections.Count == 0)
            {
                return;
            }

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
        List<Connection> connections;
        lock (_gate)
        {
            connections = [.. _connections];
        }

        foreach (var connection in connections)
        {
            connection.Close(status);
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

            switch (type)
            {
                case "ping":
                    Send(connection, new { type = "pong" });
                    return true;
                case "open":
                    return Open(connection, message);
                case "push":
                    return Push(connection, message);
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
                connection.Name = free;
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

        SetItem(connection, null);
        if (!IsOwnText(connection, itemId))
        {
            SendClosed(connection, itemId);
            return true;
        }

        try
        {
            _docs.Open(itemId, since, (state, updates) =>
            {
                SetItem(connection, itemId);
                Send(connection, since is long from
                    ? Updates(itemId, from, updates)
                    : new { type = "doc", item = itemId, version = state.Version, text = state.Text });
            });
        }
        catch (StoreException error) when (error.Code == "bad_request")
        {
            SendRejected(connection, itemId); // a version above the current one
            return true;
        }
        catch (StoreException error) when (error.Code == "not_found")
        {
            SendClosed(connection, itemId);
            return true;
        }

        // Deleted while it was opened: the tree may have been sent before the file was registered.
        if (!IsOwnText(connection, itemId))
        {
            SetItem(connection, null);
            SendClosed(connection, itemId);
        }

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

        var result = IsOwnText(connection, itemId) ? _docs.Push(itemId, version, updates) : PushResult.Closed;
        switch (result)
        {
            case PushResult.Stale:
                Send(connection, new { type = "stale", item = itemId });
                break;
            case PushResult.Rejected:
                SendRejected(connection, itemId);
                break;
            case PushResult.Closed:
                SendClosed(connection, itemId);
                break;
        }

        return true;
    }

    private bool IsOwnText(Connection connection, string itemId)
    {
        try
        {
            var item = _store.Get(itemId);
            return item.ProjectId == connection.ProjectId && item.Kind == "text";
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

    /// <summary>One browser: its socket and the queue of what it still has to get.</summary>
    private sealed class Connection(WebSocket socket, string projectId) : IDisposable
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

        public string? Item { get; set; }

        public bool Closing => _closing;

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
            lock (_sync)
            {
                _disposed = true;
                _closing = true;
                _stop.Dispose();
            }
        }
    }
}
