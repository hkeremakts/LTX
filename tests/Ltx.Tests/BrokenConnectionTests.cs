using System.Diagnostics;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>
/// A connection that is broken without being closed. It needs the real server and real time,
/// so it takes about 50 seconds and has its own class.
/// </summary>
public sealed class BrokenConnectionTests
{
    [Fact]
    public async Task Browser_that_stops_answering_disappears_within_60_seconds()
    {
        using var app = new TestApp();
        app.UseKestrel(0);
        app.StartServer();
        var address = new Uri(app.CreateClient().BaseAddress!.ToString());
        var origin = $"http://{address.Authority}";
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = address };
        client.DefaultRequestHeaders.Add("Origin", origin);
        var token = (await client.Setup(app.Code, app.Password)).Token();
        var project = app.Services.GetRequiredService<ProjectStore>().CreateProject("Paper").Id;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        using var watcher = new ClientWebSocket();
        watcher.Options.SetRequestHeader("Origin", origin);
        watcher.Options.SetRequestHeader("Cookie", $"{Auth.CookieName}={token}");
        await watcher.ConnectAsync(new Uri($"ws://{address.Authority}/ws?project={project}"), timeout.Token);
        await watcher.SendAsync(
            Encoding.UTF8.GetBytes("""{"type":"hello","name":"Watcher"}"""),
            WebSocketMessageType.Text, true, timeout.Token);
        await PeopleCount(watcher, 1, timeout.Token);

        // A browser that says hello and then never answers again, not even a ping of the server.
        using var silent = new TcpClient();
        await silent.ConnectAsync(address.Host, address.Port, timeout.Token);
        var stream = silent.GetStream();
        var request = $"GET /ws?project={project} HTTP/1.1\r\nHost: {address.Authority}\r\nOrigin: {origin}\r\n"
            + $"Cookie: {Auth.CookieName}={token}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            + $"Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))}"
            + "\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
        await stream.WriteAsync(Frame("""{"type":"hello","name":"Silent"}"""), timeout.Token);
        await PeopleCount(watcher, 2, timeout.Token);

        var since = Stopwatch.StartNew();
        await PeopleCount(watcher, 1, timeout.Token);

        Assert.True(since.Elapsed < TimeSpan.FromSeconds(65), $"It took {since.Elapsed.TotalSeconds:F0} seconds.");
    }

    /// <summary>A text frame of a client under 126 bytes; it must be masked, and zeros change nothing.</summary>
    private static byte[] Frame(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        Assert.True(data.Length < 126, "The frame of this test holds only short texts.");
        var frame = new byte[6 + data.Length];
        frame[0] = 0x81; // final text frame
        frame[1] = (byte)(0x80 | data.Length); // masked, then four bytes of mask
        data.CopyTo(frame.AsSpan(6));
        return frame;
    }

    // Reading also answers the pings of the server, so the watcher stays connected.
    private static async Task PeopleCount(ClientWebSocket socket, int count, CancellationToken stop)
    {
        var piece = new byte[65536];
        using var message = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult part;
            try
            {
                part = await socket.ReceiveAsync(new ArraySegment<byte>(piece), stop);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail($"The list of people never had {count} entries: a broken connection stayed.");
                return;
            }

            Assert.True(part.MessageType == WebSocketMessageType.Text, "The server closed the watcher.");
            message.Write(piece, 0, part.Count);
            if (!part.EndOfMessage)
            {
                continue;
            }

            using var document = JsonDocument.Parse(message.ToArray());
            message.SetLength(0);
            var root = document.RootElement;
            if (root.GetProperty("type").GetString() == "people" && root.GetProperty("people").GetArrayLength() == count)
            {
                return;
            }
        }
    }
}
