namespace Ltx.Tests;

/// <summary>A server as Plesk lays it out: the site folder inside a folder of the host.</summary>
internal sealed class TempSite : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ltx-site-").FullName;

    public TempSite(string parent = "host")
    {
        Parent = Path.Combine(_root, parent);
        Root = Path.Combine(Parent, "site");
        Directory.CreateDirectory(Root);
    }

    public string Parent { get; }
    public string Root { get; }
    public string Beside => Path.Combine(Parent, "ltx-data");
    public string AppData => Path.Combine(Root, "App_Data");
    public string Inside => Path.Combine(AppData, "ltx");
    public string Note => Path.Combine(AppData, "ltx-data.txt");

    public void WriteNote(string text)
    {
        Directory.CreateDirectory(AppData);
        File.WriteAllText(Note, text);
    }

    /// <summary>A file called ltx.db is all that the choice of the folder looks for.</summary>
    public static void PutDatabase(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "ltx.db"), "");
    }

    /// <summary>Every file and folder of the server, to see that nothing was created.</summary>
    public string[] Snapshot() =>
        Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order().ToArray();

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

/// <summary>Takes away the right to write into a folder until disposed.</summary>
internal sealed class ReadOnlyFolder : IDisposable
{
    private readonly string _folder;

    public ReadOnlyFolder(string folder)
    {
        _folder = folder;
        SetWritable(false);
    }

    public void Dispose() => SetWritable(true);

    private void SetWritable(bool writable)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("These tests run on macOS and Linux.");
        }

        var mode = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        File.SetUnixFileMode(_folder, writable ? mode | UnixFileMode.UserWrite : mode);
    }
}
