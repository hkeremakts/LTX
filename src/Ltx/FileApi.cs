using System.IO.Compression;
using System.Text;
using Microsoft.Net.Http.Headers;

namespace Ltx;

/// <summary>Upload and download over HTTP.</summary>
public static class FileApi
{
    private const string Bytes = "application/octet-stream";

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/projects/{id}/upload", Upload);
        app.MapGet("/api/items/{id}/content", (string id, HttpContext context, ProjectStore store, LiveDocs docs) =>
            Answer(() => Content(id, context, store, docs)));
        app.MapGet("/api/projects/{id}/zip", (string id, ProjectStore store, LiveDocs docs, AppPaths paths) =>
            Answer(() => Zip(id, store, docs, paths)));
    }

    private static async Task<IResult> Upload(string id, HttpRequest request, ProjectStore store)
    {
        var path = request.Query["path"].ToString();
        var replace = request.Query["replace"] == "true";
        byte[]? data;
        try
        {
            data = await ReadBody(request);
        }
        catch (BadHttpRequestException error) when (error.StatusCode != StatusCodes.Status413PayloadTooLarge)
        {
            return Security.Error("bad_request", StatusCodes.Status400BadRequest);
        }
        catch (BadHttpRequestException)
        {
            data = null; // over the limit of the server, which is above the one for a file
        }

        return Answer(() =>
        {
            if (data is null)
            {
                throw ProjectStore.FileTooLarge();
            }

            var item = store.Upload(id, path, data, replace);
            return FileKind.NotUtf8(item.Path, data)
                ? Results.Json(new { item.Id, item.ProjectId, item.Path, item.Kind, item.Size, Note = "not_utf8" })
                : Results.Json(item);
        });
    }

    /// <summary>The body, or null as soon as it is too large. The rest is not read.</summary>
    private static async Task<byte[]?> ReadBody(HttpRequest request)
    {
        using var body = new MemoryStream();
        var piece = new byte[81920];
        int count;
        while ((count = await request.Body.ReadAsync(piece, request.HttpContext.RequestAborted)) > 0)
        {
            if (body.Length + count > ProjectStore.MaxFileBytes)
            {
                return null;
            }

            body.Write(piece, 0, count);
        }

        return body.ToArray();
    }

    private static IResult Content(string id, HttpContext context, ProjectStore store, LiveDocs docs)
    {
        var item = store.Get(id);
        var data = item.Kind == "text" ? Encoding.UTF8.GetBytes(docs.Read(id).Text) : store.ReadBytes(id);
        var name = item.Path[(item.Path.LastIndexOf('/') + 1)..];
        var type = FileKind.PreviewType(name);
        if (type is null || context.Request.Query["download"] == "1")
        {
            return Results.Bytes(data, Bytes, fileDownloadName: name);
        }

        var disposition = new ContentDispositionHeaderValue("inline");
        disposition.SetHttpFileName(name);
        context.Response.Headers.ContentDisposition = disposition.ToString();
        context.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        return Results.Bytes(data, type);
    }

    private static IResult Zip(string id, ProjectStore store, LiveDocs docs, AppPaths paths)
    {
        Directory.CreateDirectory(paths.Builds);
        // The file disappears when it is closed, after sending or after an error.
        var file = new FileStream(
            Path.Combine(paths.Builds, Guid.NewGuid().ToString("N") + ".zip"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
        try
        {
            string project;
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                HashSet<string>? used = null; // the folders that hold something
                project = store.Export(id, (items, item, data) =>
                {
                    used ??= items
                        .Where(one => one.Path.Contains('/'))
                        .Select(one => ItemPath.Key(one.Path[..one.Path.LastIndexOf('/')]))
                        .ToHashSet(StringComparer.Ordinal);
                    if (data is not null)
                    {
                        // The store only knows the snapshot of a text.
                        var content = item.Kind == "text" ? LiveText(id, item.Id, store, docs) : data;
                        if (content is not null)
                        {
                            using var entry = zip.CreateEntry(item.Path).Open();
                            entry.Write(content);
                        }
                    }
                    else if (!used.Contains(ItemPath.Key(item.Path)))
                    {
                        zip.CreateEntry(item.Path + "/");
                    }
                });
            }

            file.Position = 0;
            return Results.Stream(file, "application/zip", project + ".zip");
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The text as it is now, or null if the file was deleted since the export began. A deleted
    /// project fails the whole download.
    /// </summary>
    private static byte[]? LiveText(string projectId, string itemId, ProjectStore store, LiveDocs docs)
    {
        try
        {
            return Encoding.UTF8.GetBytes(docs.Read(itemId).Text);
        }
        catch (StoreException error) when (error.Code == "not_found")
        {
            store.GetProject(projectId);
            return null;
        }
    }

    /// <summary>Runs the action and turns a refusal of the store into the error of the API.</summary>
    private static IResult Answer(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (StoreException e) when (e.Code == "bad_request")
        {
            return Security.Error("bad_request", StatusCodes.Status400BadRequest);
        }
        catch (StoreException e)
        {
            var status = e.Code switch
            {
                "not_found" => StatusCodes.Status404NotFound,
                "taken" => StatusCodes.Status409Conflict,
                "too_large" => StatusCodes.Status413PayloadTooLarge, // only an upload can be too large
                _ => StatusCodes.Status400BadRequest, // bad_name
            };
            return Results.Json(new { error = e.Code, message = e.Message }, statusCode: status);
        }
    }
}
