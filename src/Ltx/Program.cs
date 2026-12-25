using Ltx;

var started = false;
try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton(sp => AppPaths.From(
        sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHostEnvironment>()));
    builder.Services.AddSingleton<Db>();
    builder.Services.AddSingleton<Startup>();
    builder.Services.AddSingleton<RecentErrors>();
    builder.Services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<RecentErrors>());
    builder.Services.AddSingleton<Attempts>();
    builder.Services.AddSingleton<Auth>();
    builder.Services.AddSingleton<ProjectStore>();
    builder.Services.AddSingleton<LiveDocs>();
    builder.Services.AddSingleton<LiveHub>();
    builder.Services.AddSingleton<History>();
    builder.Services.AddHttpClient();
    builder.Services.AddSingleton<Tectonic>();
    builder.Services.AddSingleton<Builder>();
    builder.Services.AddSingleton<ClaudeKeys>();
    builder.Services.AddSingleton<Upkeep>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<Upkeep>());
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddMcpServer(options => options.ServerInstructions = ClaudeTools.Instructions)
        .WithHttpTransport(options => options.Stateless = true)
        .WithTools<ClaudeTools>()
        .WithRequestFilters(filters => filters.AddCallToolFilter(ClaudeTools.ExactErrors));

    var app = builder.Build();
    app.Lifetime.ApplicationStarted.Register(() => started = true);
    app.Services.GetRequiredService<Builder>(); // clears old build folders once the start is done
    Security.Use(app);
    AuthApi.Map(app);
    ProjectApi.Map(app);
    FileApi.Map(app);
    BuildApi.Map(app);
    HistoryApi.Map(app);
    ClaudeApi.Map(app);
    app.MapMcp("/mcp");
    app.Map("/ws", async (HttpContext context) =>
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await Security.Error("bad_request", StatusCodes.Status400BadRequest).ExecuteAsync(context);
            return;
        }

        var hub = context.RequestServices.GetRequiredService<LiveHub>();
        var auth = context.RequestServices.GetRequiredService<Auth>();
        var token = context.Request.Cookies[Auth.CookieName]; // other threads ask about it too
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await hub.Handle(
            socket, context.Request.Query["project"].ToString(), context.RequestAborted,
            () => auth.SessionIsLive(token));
    });
    app.Services.GetRequiredService<Startup>().Run();
    app.Run();
}
catch (Exception error) when (error is not HostAbortedException && !started)
{
    // Nobody can read the logs on the server, so a small app tells what went wrong.
    var builder = WebApplication.CreateBuilder(args);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    var app = builder.Build();
    var note = ErrorNote.From(error, TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds());
    app.Logger.LogError(error, "The app could not be built.");
    Security.UseHeaders(app);
    Security.UsePages(app);
    app.MapGet("/api/health", () => Health.Answer(new StartReport("failed", "host", null, note, null), "none"));
    app.Run();
}
