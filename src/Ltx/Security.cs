using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace Ltx;

/// <summary>What protects every request. Everything under /api and /ws is closed by default.</summary>
public static class Security
{
    private const string Policy =
        "default-src 'self'; img-src 'self' blob: data:; style-src 'self' 'unsafe-inline'; "
        + "font-src 'self' data: blob:; worker-src 'self' blob:; object-src 'none'; base-uri 'none'; "
        + "form-action 'self'; frame-ancestors 'none'";

    private const int LongestSmallBody = 64 * 1024;
    private const string HealthAddress = "/api/health";
    private const string HealthSocketAddress = "/api/health/ws";

    private static readonly string[] OpenAddresses =
        [HealthAddress, HealthSocketAddress, "/api/session", "/api/login", "/api/logout", "/api/setup"];

    public static void Use(WebApplication app)
    {
        var local = app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing");

        UseHeaders(app);
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (!local && !request.IsHttps && !Is(request.Path, HealthAddress))
            {
                context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
                context.Response.Headers.Location = UriHelper.BuildAbsolute(
                    "https", new HostString(request.Host.Host), request.PathBase, request.Path, request.QueryString);
                return;
            }

            await next(context);
        });
        UsePages(app);
        Health.Map(app); // the start check and the health addresses

        // /mcp is opened by a key only. It never looks at cookies, so it needs no check of the origin.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/mcp"))
            {
                var keys = context.RequestServices.GetRequiredService<ClaudeKeys>();
                if (keys.NameFor(GivenKey(context.Request)) is not string name)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                context.Items[ClaudeTools.NameItem] = name;
            }

            await next(context);
        });
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if ((HttpMethods.IsPost(request.Method) || AsksForSocket(request))
                && IsProtected(request.Path)
                && !Is(request.Path, HealthSocketAddress)
                && !IsOwnOrigin(request))
            {
                await Error("origin", StatusCodes.Status403Forbidden).ExecuteAsync(context);
                return;
            }

            await next(context);
        });
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (IsProtected(path) && !OpenAddresses.Any(open => Is(path, open)) && !SignedIn(context))
            {
                await Error("login", StatusCodes.Status401Unauthorized).ExecuteAsync(context);
                return;
            }

            await next(context);
        });
        // A connection that stops answering is dropped after at most 50 seconds.
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20),
            KeepAliveTimeout = TimeSpan.FromSeconds(30),
        });
    }

    /// <summary>The security headers, and the answer to an error that nothing else handled.</summary>
    internal static void UseHeaders(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            AddHeaders(context);
            try
            {
                await next(context);
            }
            catch (Exception error) when (!context.RequestAborted.IsCancellationRequested)
            {
                app.Logger.LogError(error, "A request failed.");
                if (context.Response.HasStarted)
                {
                    context.Abort();
                    return;
                }

                context.Response.Clear();
                AddHeaders(context);
                await Error("server_error", StatusCodes.Status500InternalServerError).ExecuteAsync(context);
            }
        });
    }

    // The pages come from wwwroot beside Ltx.dll, not from the content root.
    internal static void UsePages(WebApplication app)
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

    /// <summary>
    /// The JSON of a small body, or null if it has more than 64 KB. The bytes are counted while they are
    /// read, because a body need not tell its length.
    /// </summary>
    internal static async Task<JsonDocument?> ReadSmallJson(HttpRequest request)
    {
        var buffer = new byte[LongestSmallBody + 1];
        var length = await request.Body.ReadAtLeastAsync(
            buffer, buffer.Length, throwOnEndOfStream: false, request.HttpContext.RequestAborted);
        return length > LongestSmallBody
            ? null
            : JsonDocument.Parse(new MemoryStream(buffer, 0, length, writable: false));
    }

    /// <summary>Every error of the API has this form.</summary>
    internal static IResult Error(string code, int status, int? retryAfterSeconds = null)
    {
        var message = code switch
        {
            "wrong_password" => "Wrong password.",
            "wrong_code" => "Wrong setup code.",
            "bad_password" => "A password needs 1 to 1,000 characters and no control characters.",
            "wait" => string.Create(
                CultureInfo.InvariantCulture, $"Too many wrong attempts. Try again in {retryAfterSeconds} seconds."),
            "closed" => "LTX is already set up.",
            "locked" => "LTX is not set up yet.",
            "unprepared" => "The setup code is missing in this release.",
            "login" => "Please sign in.",
            "origin" => "This request did not come from the LTX page.",
            "bad_request" => "The request could not be read.",
            "server_error" => "Something went wrong on the server.",
            _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown error code."),
        };
        return new ErrorResult(Results.Json(new { error = code, message }, statusCode: status), retryAfterSeconds);
    }

    /// <summary>Sends the session cookie. An answer holds it only once.</summary>
    internal static void SendCookie(HttpContext context, string token)
    {
        var headers = context.Response.Headers;
        headers.SetCookie = new StringValues(headers.SetCookie
            .Where(cookie => cookie?.StartsWith(Auth.CookieName + "=", StringComparison.Ordinal) != true)
            .ToArray());
        var options = CookieSettings(context);
        options.MaxAge = Auth.SessionLifetime;
        context.Response.Cookies.Append(Auth.CookieName, token, options);
    }

    internal static void RemoveCookie(HttpContext context) =>
        context.Response.Cookies.Delete(Auth.CookieName, CookieSettings(context));

    /// <summary>Checks the session of the request and sends its cookie again when that is due.</summary>
    internal static bool SignedIn(HttpContext context)
    {
        var token = context.Request.Cookies[Auth.CookieName];
        var (valid, refreshed) = context.RequestServices.GetRequiredService<Auth>().CheckSession(token);
        if (refreshed)
        {
            SendCookie(context, token!);
        }

        return valid;
    }

    private static CookieOptions CookieSettings(HttpContext context) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        Secure = !context.RequestServices.GetRequiredService<IHostEnvironment>().IsDevelopment(),
    };

    private static void AddHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = Policy;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            headers.CacheControl = "no-store";
        }
    }

    /// <summary>
    /// The key in "Authorization: Bearer …" or "X-LTX-Key", never one from the address. Null if there is
    /// none, if a header that is present holds none, or if the two differ.
    /// </summary>
    private static string? GivenKey(HttpRequest request)
    {
        const string scheme = "Bearer ";
        string? bearer = null;
        if (request.Headers.TryGetValue("Authorization", out var authorization))
        {
            var value = authorization.ToString();
            bearer = value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? value[scheme.Length..].Trim() : "";
        }

        var own = request.Headers.TryGetValue("X-LTX-Key", out var header) ? header.ToString() : null;
        if (bearer is not null && own is not null && !string.Equals(bearer, own, StringComparison.Ordinal))
        {
            return null;
        }

        return bearer ?? own;
    }

    private static bool IsProtected(PathString path) =>
        path.StartsWithSegments("/api") || path.StartsWithSegments("/ws");

    private static bool Is(PathString path, string address) =>
        string.Equals(path.Value?.TrimEnd('/'), address, StringComparison.OrdinalIgnoreCase);

    // UseWebSockets has not run yet, so the headers tell. HTTP/2 asks with CONNECT.
    private static bool AsksForSocket(HttpRequest request) =>
        HttpMethods.IsConnect(request.Method)
        || request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase);

    private static bool IsOwnOrigin(HttpRequest request) =>
        Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
        && string.Equals(origin.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)
        && origin.Port == (request.Host.Port ?? (request.IsHttps ? 443 : 80));

    private sealed class ErrorResult(IResult body, int? retryAfterSeconds) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            if (retryAfterSeconds is int seconds)
            {
                httpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            }

            return body.ExecuteAsync(httpContext);
        }
    }
}
