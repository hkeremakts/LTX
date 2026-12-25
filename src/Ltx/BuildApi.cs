using System.Text.Json;

namespace Ltx;

/// <summary>Building a project and reading its PDF.</summary>
public static class BuildApi
{
    public static void Map(WebApplication app)
    {
        app.MapPost("/api/projects/{id}/build", Build);
        app.MapGet("/api/projects/{id}/pdf", Pdf);
    }

    private static async Task<IResult> Build(string id, HttpContext context, Builder builder)
    {
        // The same rule as for joining a project (LiveHub.Join).
        var by = (await Name(context))?.Trim();
        if (by is null || by.EnumerateRunes().Count() is 0 or > 40 || by.Any(char.IsControl))
        {
            return Security.Error("bad_request", StatusCodes.Status400BadRequest);
        }

        try
        {
            return Results.Json(await builder.Build(id, by));
        }
        catch (StoreException e) when (e.Code == "not_found")
        {
            return NotFound(e);
        }
    }

    private static IResult Pdf(string id, HttpContext context, ProjectStore store, Builder builder)
    {
        try
        {
            store.GetProject(id);
        }
        catch (StoreException e) when (e.Code == "not_found")
        {
            return NotFound(e);
        }

        if (builder.PdfFile(id) is not string file)
        {
            return NotFound(new StoreException("not_found", "Not found. It may have been deleted."));
        }

        // A new build may replace the file while it is sent.
        var pdf = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Delete | FileShare.Read);
        context.Response.Headers.ContentDisposition = "inline";
        return Results.File(pdf, "application/pdf", enableRangeProcessing: true);
    }

    private static IResult NotFound(StoreException e) =>
        Results.Json(new { error = e.Code, message = e.Message }, statusCode: StatusCodes.Status404NotFound);

    /// <summary>The text "name" of the body, or null.</summary>
    private static async Task<string?> Name(HttpContext context)
    {
        try
        {
            using var body = await JsonDocument.ParseAsync(
                context.Request.Body, cancellationToken: context.RequestAborted);
            return body.RootElement.ValueKind == JsonValueKind.Object
                && body.RootElement.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String
                    ? name.GetString()
                    : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null; // broken JSON, or a text with half of a surrogate pair
        }
    }
}
