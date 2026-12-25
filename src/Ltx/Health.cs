using System.Net.WebSockets;

namespace Ltx;

/// <summary>The public health addresses. They work even after a failed start.</summary>
public static class Health
{
    private const string Address = "/api/health";
    private const string SocketAddress = "/api/health/ws";

    public static void Map(WebApplication app)
    {
        var startup = app.Services.GetRequiredService<Startup>();

        // After a failed start nothing but the health addresses may reach the app.
        app.Use(async (context, next) =>
        {
            if (startup.Report.State == "failed" && NeedsStart(context.Request.Path))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsJsonAsync(
                    new { error = "not_started", message = "LTX could not start. See /status.html." });
                return;
            }

            await next(context);
        });

        app.MapGet(Address, () =>
        {
            startup.RetryIfDue();
            var report = startup.Report;
            return Answer(report, Backup(app.Services, report));
        });
        app.Map(SocketAddress, SayHello);
    }

    /// <summary>tools/deploy.sh searches this answer, so names and compact form must stay.</summary>
    internal static IResult Answer(StartReport report, string backup) => Results.Json(new
    {
        version = AppPaths.VersionOf(AppContext.BaseDirectory),
        state = report.State,
        step = report.Step,
        reason = report.Reason,
        error = report.Error,
        data = report.Data,
        bits = Environment.Is64BitProcess ? 64 : 32,
        backup,
    });

    /// <summary>After a failed start there may be no data folder, so AppPaths is not asked for.</summary>
    private static string Backup(IServiceProvider services, StartReport report) => report.State == "ok"
        ? Upkeep.BackupState(
            services.GetRequiredService<AppPaths>().Backups, services.GetRequiredService<TimeProvider>().GetUtcNow())
        : "none";

    private static bool NeedsStart(PathString path)
    {
        if (!path.StartsWithSegments("/api") && !path.StartsWithSegments("/ws") && !path.StartsWithSegments("/mcp"))
        {
            return false;
        }

        var address = path.Value!.TrimEnd('/');
        return !address.Equals(Address, StringComparison.OrdinalIgnoreCase)
            && !address.Equals(SocketAddress, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task SayHello(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await socket.SendAsync("hello"u8.ToArray(), WebSocketMessageType.Text, true, limit.Token);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token);
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException)
        {
            // The visitor left or did not answer. That is no fault of the app.
        }
    }
}
