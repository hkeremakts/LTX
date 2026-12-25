using System.Text.Json;

namespace Ltx;

/// <summary>Setup, sign-in, password change, sign-out and the recent errors.</summary>
public static class AuthApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/session", Session);
        app.MapPost("/api/setup", SetUp);
        app.MapPost("/api/login", Login);
        app.MapPost("/api/password", ChangePassword);
        app.MapPost("/api/logout", Logout);
        app.MapGet("/api/errors", (RecentErrors errors) => Results.Json(errors.List()));
    }

    private static IResult Session(HttpContext context, Auth auth)
    {
        var loggedIn = Security.SignedIn(context);
        return Results.Json(new { loggedIn, password = auth.State() });
    }

    private static async Task<IResult> SetUp(HttpContext context, Auth auth)
    {
        // After a setup the answer is the same for everything, so nothing is read.
        if (auth.IsSetUp())
        {
            return Security.Error("closed", StatusCodes.Status404NotFound);
        }

        if (await Read(context.Request, "code", "password") is not [var code, var password])
        {
            return BadRequest();
        }

        return Answer(context, auth.SetUp(code, password, Ip(context)), StatusCodes.Status401Unauthorized);
    }

    private static async Task<IResult> Login(HttpContext context, Auth auth)
    {
        if (await Read(context.Request, "password") is not [var password])
        {
            return BadRequest();
        }

        var result = auth.Login(password, Ip(context), context.Request.Cookies[Auth.CookieName]);
        return Answer(context, result, StatusCodes.Status401Unauthorized);
    }

    private static async Task<IResult> ChangePassword(HttpContext context, Auth auth)
    {
        if (await Read(context.Request, "current", "next") is not [var current, var next])
        {
            return BadRequest();
        }

        var result = auth.ChangePassword(current, next, context.Request.Cookies[Auth.CookieName] ?? "");
        return Answer(context, result, StatusCodes.Status403Forbidden);
    }

    private static IResult Logout(HttpContext context, Auth auth)
    {
        auth.Logout(context.Request.Cookies[Auth.CookieName]);
        Security.RemoveCookie(context);
        return Results.NoContent();
    }

    /// <summary>204 with the cookie, or the error. A wrong password is 401 at login and 403 at a change.</summary>
    private static IResult Answer(HttpContext context, LoginResult result, int wrongPasswordStatus)
    {
        if (result.Error is null)
        {
            Security.SendCookie(context, result.Token!);
            return Results.NoContent();
        }

        var status = result.Error switch
        {
            "wrong_password" => wrongPasswordStatus,
            "wrong_code" => StatusCodes.Status401Unauthorized,
            "bad_password" => StatusCodes.Status400BadRequest,
            "wait" => StatusCodes.Status429TooManyRequests,
            "closed" => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status403Forbidden, // locked, unprepared
        };
        return Security.Error(result.Error, status, result.RetryAfterSeconds);
    }

    private static IResult BadRequest() => Security.Error("bad_request", StatusCodes.Status400BadRequest);

    // The test server has no address. All such requests count as one visitor.
    private static string Ip(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    /// <summary>
    /// The named texts of a JSON object, or null if the body is not like that. Read by hand,
    /// because parameter binding would answer broken JSON with an empty 400.
    /// </summary>
    private static async Task<string[]?> Read(HttpRequest request, params string[] names)
    {
        try
        {
            using var document = await Security.ReadSmallJson(request);
            if (document is null)
            {
                return null;
            }

            var values = new string[names.Length];
            for (var i = 0; i < names.Length; i++)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty(names[i], out var value)
                    || value.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                values[i] = value.GetString()!;
            }

            return values;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            return null;
        }
    }
}
