using System.Text.Json;

namespace Ltx;

/// <summary>Making, listing and disconnecting the keys of Claude from the web app.</summary>
public static class ClaudeApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/claude", (ClaudeKeys keys) => Results.Json(keys.List()));
        app.MapPost("/api/claude", Create);
        app.MapPost("/api/claude/{id}/revoke", (string id, ClaudeKeys keys) =>
        {
            keys.Revoke(id);
            return Results.NoContent();
        });
    }

    private static async Task<IResult> Create(HttpRequest request, ClaudeKeys keys)
    {
        if (await ReadName(request) is not string name)
        {
            return BadRequest();
        }

        string key;
        try
        {
            key = keys.Create(name).Key;
        }
        catch (StoreException error) when (error.Code == "bad_request")
        {
            return BadRequest();
        }

        var url = $"{request.Scheme}://{request.Host.ToUriComponent()}/mcp";
        var value = "Bearer " + key;
        return Results.Json(new
        {
            key,
            url,
            header = "Authorization",
            value,
            command = $"claude mcp add --transport http ltx {url} --header \"Authorization: {value}\"",
        });
    }

    /// <summary>The text "name" of a JSON object, or null if the body is not like that.</summary>
    private static async Task<string?> ReadName(HttpRequest request)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(
                request.Body, cancellationToken: request.HttpContext.RequestAborted);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String
                    ? name.GetString()
                    : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            return null;
        }
    }

    private static IResult BadRequest() => Security.Error("bad_request", StatusCodes.Status400BadRequest);
}
