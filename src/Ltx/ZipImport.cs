using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Ltx;

public sealed record ImportNote(string Path, string Message);

/// <summary>
/// Makes a new project from a ZIP file. Nothing of the ZIP is written to the disk under its own name, and
/// only one file at a time is unpacked into memory.
/// </summary>
internal static partial class ZipImport
{
    private const int MostEntries = 20_000;
    private const long MostContent = 100L * 1024 * 1024;

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(number =>
    {
        var value = (uint)number;
        for (var bit = 0; bit < 8; bit++)
        {
            value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320u : value >> 1;
        }

        return value;
    }).ToArray();

    /// <summary>A file, or a folder if there is no entry. Written is the path that a note shows.</summary>
    private sealed record Planned(string Path, string Written, ZipArchiveEntry? File);

    public static (Project Project, IReadOnlyList<ImportNote> Notes) Run(
        Stream zip, string name, ProjectStore store, CancellationToken aborted)
    {
        try
        {
            using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count > MostEntries)
            {
                throw ProjectStore.TooManyItems();
            }

            // Everything that needs no unpacking happens before the transaction, which blocks the others.
            var notes = new List<ImportNote>();
            var plan = Plan(TopFolderDropped(Wanted(archive)), notes);
            var project = store.Import(name, add => Fill(plan, notes, add, aborted));
            return (project, notes);
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        {
            throw Damaged();
        }
    }

    /// <summary>The entries that are not left out without a note, with "/" in their names.</summary>
    private static List<(string Name, ZipArchiveEntry Entry)> Wanted(ZipArchive archive)
    {
        var wanted = new List<(string Name, ZipArchiveEntry Entry)>();
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            while (name.StartsWith("./", StringComparison.Ordinal))
            {
                name = name[2..];
            }

            if (name.Length == 0 || IsLeftOut(name))
            {
                continue;
            }

            if (entry.IsEncrypted && !name.EndsWith('/'))
            {
                throw BadZip("This ZIP file has a password. Make one without a password.");
            }

            wanted.Add((name, entry));
        }

        return wanted;
    }

    private static bool IsLeftOut(string name)
    {
        var parts = name.Split('/');
        return parts[..^1].Any(folder => Same(folder, "__MACOSX") || Same(folder, ".git"))
            || Same(parts[^1], ".DS_Store") || Same(parts[^1], "Thumbs.db") || Same(parts[^1], "desktop.ini");
    }

    /// <summary>Without the folders that hold everything, one inside the other.</summary>
    private static List<(string Name, ZipArchiveEntry Entry)> TopFolderDropped(
        List<(string Name, ZipArchiveEntry Entry)> entries)
    {
        var file = entries.Find(one => !one.Name.EndsWith('/')).Name ?? throw NoFiles();
        var dropped = 0;
        for (var slash = file.IndexOf('/'); slash >= 0; slash = file.IndexOf('/', dropped))
        {
            var folder = file.AsSpan(dropped, slash + 1 - dropped);
            // Any name is dropped, also one that a path cannot have. But "/x" and "../x" are not in a folder,
            // so they are kept as they are and refused.
            if (file[dropped..slash] is "" or "." or "..")
            {
                break;
            }

            var all = true;
            foreach (var (name, _) in entries)
            {
                // A shorter name is the entry of a folder that is dropped already.
                if (name.Length > dropped && !name.AsSpan(dropped).StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                {
                    all = false;
                    break;
                }
            }

            if (!all)
            {
                break;
            }

            dropped = slash + 1;
        }

        return entries
            .Where(one => one.Name.Length > dropped)
            .Select(one => (one.Name[dropped..], one.Entry))
            .ToList();
    }

    /// <summary>What can be imported, with a note for every path that cannot.</summary>
    private static List<Planned> Plan(List<(string Name, ZipArchiveEntry Entry)> entries, List<ImportNote> notes)
    {
        var plan = new List<Planned>();
        var seen = new Dictionary<string, (string Path, bool IsFile)>(StringComparer.Ordinal);
        var certain = new HashSet<string>(StringComparer.Ordinal); // items that will be there for sure
        var files = 0;
        foreach (var (name, entry) in entries)
        {
            var isFile = !name.EndsWith('/');
            var written = isFile ? name : name[..^1];
            string clean;
            try
            {
                clean = ItemPath.Clean(written);
            }
            catch (StoreException error)
            {
                notes.Add(new ImportNote(written, error.Message));
                continue;
            }

            var path = Place(seen, clean, isFile);
            if (path is null)
            {
                notes.Add(new ImportNote(written, "This name is already used."));
                continue;
            }

            plan.Add(new Planned(path, written, isFile ? entry : null));
            files += isFile ? 1 : 0;

            // A file that may be too large is only known to stay after it is unpacked.
            if (!isFile || Math.Max(entry.Length, entry.CompressedLength) <= ProjectStore.MaxFileBytes)
            {
                for (var end = path.Length; end > 0; end = path.LastIndexOf('/', end - 1))
                {
                    certain.Add(ItemPath.Key(path[..end]));
                }
            }
        }

        if (files == 0)
        {
            throw NoFiles();
        }

        ProjectStore.CheckCount(certain.Count);
        return plan;
    }

    /// <summary>
    /// The path with the spelling of the folders that were seen first, or null if the name is already used.
    /// A folder may be listed again.
    /// </summary>
    private static string? Place(Dictionary<string, (string Path, bool IsFile)> seen, string clean, bool isFile)
    {
        var parts = clean.Split('/');
        var path = "";
        for (var i = 0; i < parts.Length; i++)
        {
            var next = i == 0 ? parts[i] : $"{path}/{parts[i]}";
            var last = i == parts.Length - 1;
            var key = ItemPath.Key(next);
            if (!seen.TryGetValue(key, out var known))
            {
                seen.Add(key, (next, last && isFile));
                path = next;
            }
            else if (known.IsFile || (last && isFile))
            {
                return null;
            }
            else
            {
                path = known.Path;
            }
        }

        return path;
    }

    /// <summary>Unpacks and stores the plan. Returns the id of the main file, or null.</summary>
    private static string? Fill(
        List<Planned> plan, List<ImportNote> notes, Func<string, byte[]?, string?, string> add,
        CancellationToken aborted)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var documents = new List<(string Path, string Id, bool HasClass)>(); // the text files *.tex at the top
        var piece = new byte[81920];
        using var kept = new MemoryStream();
        long total = 0;
        var files = 0;

        void AddFolders(string path)
        {
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
            {
                AddFolder(path[..slash]);
            }
        }

        void AddFolder(string path)
        {
            if (folders.Add(ItemPath.Key(path)))
            {
                add(path, null, null);
            }
        }

        foreach (var (path, written, file) in plan)
        {
            aborted.ThrowIfCancellationRequested(); // rolls everything back
            if (file is null)
            {
                AddFolders(path);
                AddFolder(path);
                continue;
            }

            var data = Unpack(file, kept, piece, ref total);
            if (data is null)
            {
                notes.Add(new ImportNote(written, ProjectStore.FileTooLarge().Message));
                continue;
            }

            AddFolders(path);
            files++;
            if (!FileKind.TryText(path, data, out var text))
            {
                add(path, data, null);
                if (FileKind.NotUtf8(path, data))
                {
                    notes.Add(new ImportNote(written, "It cannot be edited until it is saved as UTF-8."));
                }

                continue;
            }

            var id = add(path, null, text);
            if (!path.Contains('/') && path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
            {
                documents.Add((path, id, DocumentClass().IsMatch(text)));
            }
        }

        aborted.ThrowIfCancellationRequested(); // nearly the last moment before the commit
        return files == 0 ? throw NoFiles() : MainFile(documents);
    }

    private static string? MainFile(List<(string Path, string Id, bool HasClass)> documents)
    {
        var withClass = documents.Where(one => one.HasClass).OrderBy(one => one.Path, StringComparer.Ordinal).ToList();
        var candidates = withClass.Count > 0 ? withClass : documents;
        var main = candidates.Find(one => Same(one.Path, "main.tex")).Id;
        return main ?? (withClass.Count > 0 || documents.Count == 1 ? candidates[0].Id : null);
    }

    /// <summary>
    /// The content of a file, or null if it is too large for a file. It counts to the total in any case.
    /// The claimed size is not trusted, and the checksum is not checked by the library.
    /// </summary>
    private static byte[]? Unpack(ZipArchiveEntry entry, MemoryStream kept, byte[] piece, ref long total)
    {
        kept.SetLength(0);
        var crc = uint.MaxValue;
        long size = 0;
        using var content = entry.Open();
        int count;
        while ((count = content.Read(piece)) > 0)
        {
            total += count;
            if (total > MostContent)
            {
                throw new StoreException("too_large", "The content of a ZIP file can have at most 100 MB.");
            }

            foreach (var one in piece.AsSpan(0, count))
            {
                crc = CrcTable[(byte)(crc ^ one)] ^ (crc >> 8);
            }

            size += count;
            if (size <= ProjectStore.MaxFileBytes)
            {
                kept.Write(piece, 0, count);
            }
        }

        if (~crc != entry.Crc32)
        {
            throw Damaged();
        }

        return size > ProjectStore.MaxFileBytes ? null : kept.ToArray();
    }

    private static bool Same(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    private static StoreException BadZip(string message) => new("bad_zip", message);

    private static StoreException Damaged() => BadZip("This is not a ZIP file, or it is damaged.");

    private static StoreException NoFiles() => BadZip("This ZIP file has no files.");

    // \documentclass or \documentstyle in a line, with no unescaped % before it.
    [GeneratedRegex(
        @"^(?:[^\\%\n]|\\.)*\\document(?:class|style)", RegexOptions.Multiline | RegexOptions.NonBacktracking)]
    private static partial Regex DocumentClass();
}
