namespace Ltx;

/// <summary>Where the app keeps its files. Place is "beside", "inside" or "fixed".</summary>
public sealed record AppPaths(string DataDir, string Place, string Version)
{
    /// <summary>&lt;site&gt;/App_Data/logs on the server, otherwise null.</summary>
    public string? Logs { get; init; }

    public string Database => Path.Combine(DataDir, "ltx.db");
    public string Tools => Path.Combine(DataDir, "tools");
    public string Builds => Path.Combine(DataDir, "builds");
    public string Pdfs => Path.Combine(DataDir, "pdf");
    public string Backups => Path.Combine(DataDir, "backups");

    public static AppPaths From(IConfiguration config, IHostEnvironment env)
    {
        var site = SiteRoot(AppContext.BaseDirectory);
        var version = VersionOf(AppContext.BaseDirectory);
        var logs = site is null ? null : Path.Combine(site, "App_Data", "logs");

        var fixedDir = config["LTX_DATA_DIR"];
        if (!string.IsNullOrEmpty(fixedDir))
        {
            return new AppPaths(fixedDir, "fixed", version) { Logs = logs };
        }

        if (site is not null)
        {
            var choice = DataFolder.Choose(site);
            return new AppPaths(choice.Folder, choice.Place, version) { Logs = logs };
        }

        if (env.IsDevelopment())
        {
            var local = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "..", ".local", "data"));
            return new AppPaths(local, "fixed", version);
        }

        throw new StartException("no_data_folder");
    }

    /// <summary>"&lt;site&gt;/releases/&lt;id&gt;/" gives "&lt;site&gt;", anything else null.</summary>
    public static string? SiteRoot(string baseDirectory)
    {
        var releases = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(baseDirectory));
        return string.Equals(Path.GetFileName(releases), "releases", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(releases)
            : null;
    }

    /// <summary>The name of the release folder, otherwise "dev".</summary>
    internal static string VersionOf(string baseDirectory) =>
        SiteRoot(baseDirectory) is null
            ? "dev"
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(baseDirectory));
}

public sealed class StartException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}
