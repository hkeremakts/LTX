<%@ WebHandler Language="C#" Class="EchoTest" %>
// Temporary host test: repeats short messages back to the sender, nothing else.
using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.WebSockets;

public class EchoTest : IHttpHandler {
    public bool IsReusable { get { return false; } }

    public void ProcessRequest(HttpContext context) {
        if (!context.IsWebSocketRequest) {
            context.Response.ContentType = "text/plain";
            context.Response.Write("websocket only\n");
            return;
        }
        try { context.AcceptWebSocketRequest(Echo); }
        catch (Exception e) {
            context.Response.StatusCode = 500;
            context.Response.TrySkipIisCustomErrors = true;
            context.Response.Write(e.GetType().Name + ": " + e.Message);
        }
    }

    static async Task Echo(AspNetWebSocketContext context) {
        var buffer = new ArraySegment<byte>(new byte[256]);
        using (var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5))) {
            while (context.WebSocket.State == WebSocketState.Open) {
                var got = await context.WebSocket.ReceiveAsync(buffer, limit.Token);
                if (got.MessageType == WebSocketMessageType.Close) {
                    await context.WebSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", limit.Token);
                    return;
                }
                await context.WebSocket.SendAsync(new ArraySegment<byte>(buffer.Array, 0, got.Count), got.MessageType, got.EndOfMessage, limit.Token);
            }
        }
    }
}
