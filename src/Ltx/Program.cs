using Ltx;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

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

    var app = builder.Build();
    app.Lifetime.ApplicationStarted.Register(() => started = true);
    Health.Map(app);
    app.UseWebSockets();
    UsePages(app);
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
    UsePages(app);
    app.MapGet("/api/health", () => Health.Answer(new StartReport("failed", "host", null, note, null)));
    app.Run();
}

// The pages come from wwwroot beside Ltx.dll, not from the content root.
static void UsePages(WebApplication app)
{
    var folder = Path.Combine(AppContext.BaseDirectory, "wwwroot");
    if (!Directory.Exists(folder))
    {
        app.Logger.LogError("The folder wwwroot is missing.");
        return;
    }

    var files = new PhysicalFileProvider(folder);
    var types = new FileExtensionContentTypeProvider();
    types.Mappings[".mjs"] = "text/javascript";
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = files,
        ContentTypeProvider = types,
        OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
    });
}
