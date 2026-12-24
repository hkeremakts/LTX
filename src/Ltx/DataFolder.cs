using System.Diagnostics;

namespace Ltx;

public sealed record DataChoice(string Folder, string Place, bool Remembered);

/// <summary>
/// The data folder of the server: "beside" is &lt;site&gt;/../ltx-data, "inside" is &lt;site&gt;/App_Data/ltx.
/// The note App_Data/ltx-data.txt remembers which of the two holds the data.
/// </summary>
public static class DataFolder
{
    private const string Beside = "beside";
    private const string Inside = "inside";
    private const string DatabaseName = "ltx.db";

    public static DataChoice Choose(string siteRoot)
    {
        var site = Path.TrimEndingDirectorySeparator(Path.GetFullPath(siteRoot));
        var parent = Path.GetDirectoryName(site);
        var beside = parent is null ? null : Path.Combine(parent, "ltx-data");
        var inside = Path.Combine(AppData(site), "ltx");

        var note = ReadNote(site);
        if (note is not null)
        {
            var noted = note switch
            {
                Beside when beside is not null => beside,
                Inside => inside,
                _ => throw new StartException("bad_note"),
            };
            if (!Directory.Exists(noted))
            {
                throw new StartException("folder_missing");
            }

            if (!CanWrite(noted))
            {
                throw new StartException("folder_not_writable");
            }

            if (!File.Exists(Path.Combine(noted, DatabaseName)))
            {
                throw new StartException("database_missing");
            }

            return new DataChoice(noted, note, Remembered: true);
        }

        var databaseBeside = beside is not null && File.Exists(Path.Combine(beside, DatabaseName));
        var databaseInside = File.Exists(Path.Combine(inside, DatabaseName));
        if (databaseBeside && databaseInside)
        {
            throw new StartException("two_databases");
        }

        if (databaseBeside)
        {
            return new DataChoice(beside!, Beside, Remembered: false);
        }

        if (databaseInside)
        {
            return new DataChoice(inside, Inside, Remembered: false);
        }

        if (beside is not null && !MayBeServed(parent!) && CreateWritable(beside))
        {
            return new DataChoice(beside, Beside, Remembered: false);
        }

        return CreateWritable(inside)
            ? new DataChoice(inside, Inside, Remembered: false)
            : throw new StartException("folder_not_writable");
    }

    public static void Remember(string siteRoot, string place)
    {
        var note = Note(siteRoot);
        var temporary = $"{note}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(AppData(siteRoot));
            File.WriteAllText(temporary, place);
            File.Move(temporary, note, overwrite: true);
        }
        catch (Exception error) when (IsFileError(error))
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }

            throw new StartException("cannot_remember");
        }
    }

    public static IDisposable Lock(string siteRoot, TimeSpan wait)
    {
        var appData = AppData(siteRoot);
        if (!CreateWritable(appData))
        {
            throw new StartException("cannot_remember");
        }

        var file = Path.Combine(appData, "ltx-data.lock");
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (UnauthorizedAccessException)
            {
                throw new StartException("cannot_remember");
            }
            catch (IOException)
            {
                if (waited.Elapsed >= wait)
                {
                    throw new StartException("lock_timeout");
                }

                Thread.Sleep(50);
            }
        }
    }

    /// <summary>Creates the folder if it is missing and says whether it can be written.</summary>
    internal static bool CreateWritable(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception error) when (IsFileError(error))
        {
            return false;
        }

        return CanWrite(folder);
    }

    private static bool CanWrite(string folder)
    {
        var probe = Path.Combine(folder, $"ltx-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(probe, "ltx");
            var read = File.ReadAllText(probe);
            File.Delete(probe);
            return read == "ltx";
        }
        catch (Exception error) when (IsFileError(error))
        {
            return false;
        }
    }

    // Only a missing file means "no note". A note that cannot be read must stop the start.
    private static string? ReadNote(string site)
    {
        try
        {
            return File.ReadAllText(Note(site)).Trim();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    // True if another website could serve what is put into the parent of the site.
    private static bool MayBeServed(string parent)
    {
        for (var folder = new DirectoryInfo(parent); folder is not null; folder = folder.Parent)
        {
            if (folder.Name.ToLowerInvariant() is "httpdocs" or "httpsdocs" or "wwwroot")
            {
                return true;
            }
        }

        try
        {
            return File.Exists(Path.Combine(parent, "web.config"))
                || Directory.EnumerateFiles(parent, "index.*").Any();
        }
        catch (Exception error) when (IsFileError(error))
        {
            return true; // it cannot be checked, so the folder inside is the safe one
        }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;

    private static string AppData(string siteRoot) => Path.Combine(siteRoot, "App_Data");

    private static string Note(string siteRoot) => Path.Combine(AppData(siteRoot), "ltx-data.txt");
}
