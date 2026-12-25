using System.Text.Json;

namespace Ltx;

/// <summary>Projects, folders and files over HTTP.</summary>
public static class ProjectApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/projects", (ProjectStore store) => Answer(() => Results.Json(store.Projects())));
        app.MapPost("/api/projects", (HttpRequest request, ProjectStore store) =>
            WithBody(request, ["name"], values => Results.Json(store.CreateProject(values[0]))));
        app.MapGet("/api/projects/deleted", (ProjectStore store) =>
            Answer(() => Results.Json(store.DeletedProjects())));

        app.MapPost("/api/projects/{id}/rename", (string id, HttpRequest request, ProjectStore store) =>
            WithBody(request, ["name"], values =>
            {
                store.RenameProject(id, values[0]);
                return Results.NoContent();
            }));
        app.MapPost("/api/projects/{id}/delete", (string id, ProjectStore store) => Answer(() =>
        {
            store.DeleteProject(id);
            return Results.NoContent();
        }));
        app.MapPost("/api/projects/{id}/restore", (string id, ProjectStore store) => Answer(() =>
        {
            store.RestoreProject(id);
            return Results.NoContent();
        }));
        app.MapPost("/api/projects/{id}/main", (string id, HttpRequest request, ProjectStore store) =>
            WithBody(request, ["itemId"], values =>
            {
                store.SetMainFile(id, values[0]);
                return Results.NoContent();
            }));

        app.MapGet("/api/projects/{id}/deleted", (string id, ProjectStore store) =>
            Answer(() => Results.Json(store.Deleted(id))));
        app.MapGet("/api/projects/{id}/items", (string id, ProjectStore store) => Answer(() =>
            Results.Json(new { project = store.GetProject(id), items = store.Items(id) })));
        app.MapPost("/api/projects/{id}/items", (string id, HttpRequest request, ProjectStore store) =>
            WithBody(request, ["path", "kind"], values => values[1] switch
            {
                "text" => Results.Json(store.CreateText(id, values[0], "")),
                "folder" => Results.Json(store.CreateFolder(id, values[0])),
                _ => BadRequest(),
            }));

        app.MapPost("/api/items/{id}/move", (string id, HttpRequest request, ProjectStore store) =>
            WithBody(request, ["path"], values => Results.Json(store.Move(id, values[0]))));
        app.MapPost("/api/items/{id}/delete", (string id, ProjectStore store) => Answer(() =>
        {
            store.Delete(id);
            return Results.NoContent();
        }));
        app.MapPost("/api/items/{id}/restore", (string id, ProjectStore store) =>
            Answer(() => Results.Json(store.Restore(id))));
        app.MapGet("/api/items/{id}/text", (string id, LiveDocs docs) =>
            Answer(() => Results.Json(new { text = docs.Read(id).Text })));
    }

    /// <summary>Runs the action and turns a refusal of the store into the error of the API.</summary>
    private static IResult Answer(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (StoreException e)
        {
            if (e.Code == "bad_request")
            {
                return BadRequest();
            }

            var status = e.Code switch
            {
                "not_found" => StatusCodes.Status404NotFound,
                "taken" => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status400BadRequest, // bad_name, too_large
            };
            return Results.Json(new { error = e.Code, message = e.Message }, statusCode: status);
        }
    }

    /// <summary>
    /// Reads the named texts of a JSON object before anything is looked up. Read by hand,
    /// because parameter binding would answer broken JSON with an empty 400.
    /// </summary>
    private static async Task<IResult> WithBody(HttpRequest request, string[] names, Func<string[], IResult> action)
    {
        var values = new string[names.Length];
        try
        {
            using var document = await Security.ReadSmallJson(request);
            if (document is null)
            {
                return BadRequest();
            }

            for (var i = 0; i < names.Length; i++)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty(names[i], out var value)
                    || value.ValueKind != JsonValueKind.String)
                {
                    return BadRequest();
                }

                values[i] = value.GetString()!;
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            return BadRequest();
        }

        return Answer(() => action(values));
    }

    private static IResult BadRequest() => Security.Error("bad_request", StatusCodes.Status400BadRequest);
}
