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

    var app = builder.Build();
    app.Lifetime.ApplicationStarted.Register(() => started = true);
    Security.Use(app);
    AuthApi.Map(app);
    ProjectApi.Map(app);
    FileApi.Map(app);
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
    app.MapGet("/api/health", () => Health.Answer(new StartReport("failed", "host", null, note, null)));
    app.Run();
}
