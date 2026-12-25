using System.Globalization;
using System.Text.Json.Nodes;

namespace Ltx;

/// <summary>The history of a file over HTTP.</summary>
public static class HistoryApi
{
    private const int PageSize = 50;

    public static void Map(WebApplication app)
    {
        // The numbers are read by hand, because parameter binding would answer with an empty 400.
        app.MapGet("/api/items/{id}/history", (string id, HttpRequest request, History history) =>
        {
            long? before = null;
            if (request.Query.ContainsKey("before"))
            {
                if (!TryNumber(request, "before", out var number))
                {
                    return BadRequest();
                }

                before = number;
            }

            return Answer(() => Results.Json(history.List(id, before, PageSize)));
        });
        app.MapGet("/api/items/{id}/changes", (string id, HttpRequest request, History history) =>
            TryNumber(request, "from", out var from)
                ? Answer(() =>
                {
                    var changes = history.Since(id, from);
                    return Results.Json(new
                    {
                        from = changes.From,
                        text = changes.Text,
                        version = changes.Version,
                        updates = changes.Updates.Select(one => new
                        {
                            clientId = one.ClientId,
                            author = one.Author,
                            changes = JsonNode.Parse(one.Changes),
                        }),
                    });
                })
                : BadRequest());
    }

    private static bool TryNumber(HttpRequest request, string name, out long number) =>
        long.TryParse(request.Query[name].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static IResult Answer(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (StoreException e)
        {
            return e.Code == "not_found"
                ? Results.Json(new { error = e.Code, message = e.Message }, statusCode: StatusCodes.Status404NotFound)
                : BadRequest();
        }
    }

    private static IResult BadRequest() => Security.Error("bad_request", StatusCodes.Status400BadRequest);
}
