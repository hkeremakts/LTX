using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Ltx.Tests;

public sealed class AppPathsTests
{
    private sealed class FakeEnvironment(string name, string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Ltx";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static IConfiguration Config(string? dataDir = null) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["LTX_DATA_DIR"] = dataDir })
            .Build();

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "ltx-paths");

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public void LTX_DATA_DIR_wins(string environment)
    {
        var paths = AppPaths.From(Config(Root), new FakeEnvironment(environment, Root));

        Assert.Equal(Root, paths.DataDir);
        Assert.Equal("fixed", paths.Place);
        Assert.Equal("dev", paths.Version);
        Assert.Null(paths.Logs);
    }

    [Fact]
    public void Development_uses_local_data_two_folders_above_the_content_root()
    {
        var contentRoot = Path.Combine(Root, "src", "Ltx");

        var paths = AppPaths.From(Config(), new FakeEnvironment("Development", contentRoot));

        Assert.Equal(Path.GetFullPath(Path.Combine(Root, ".local", "data")), Path.GetFullPath(paths.DataDir));
        Assert.Equal("fixed", paths.Place);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void No_data_folder_outside_server_and_Development(string? dataDir)
    {
        var error = Assert.Throws<StartException>(
            () => AppPaths.From(Config(dataDir), new FakeEnvironment("Production", Root)));

        Assert.Equal("no_data_folder", error.Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SiteRoot_is_the_folder_above_releases(bool trailingSlash)
    {
        var release = Path.Combine(Root, "releases", "20261225120000-abc1234");

        var site = AppPaths.SiteRoot(trailingSlash ? release + Path.DirectorySeparatorChar : release);

        Assert.Equal(Root, site);
    }

    [Theory]
    [InlineData("")]
    [InlineData("releases")]
    [InlineData("bin/Debug/net10.0")]
    public void SiteRoot_is_null_outside_a_release_folder(string below)
    {
        Assert.Null(AppPaths.SiteRoot(Path.Combine(Root, below) + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void Files_of_the_app_are_in_the_data_folder()
    {
        var paths = new AppPaths(Root, "fixed", "dev");

        Assert.Equal(Path.Combine(Root, "ltx.db"), paths.Database);
        Assert.Equal(Path.Combine(Root, "tools"), paths.Tools);
        Assert.Equal(Path.Combine(Root, "builds"), paths.Builds);
        Assert.Equal(Path.Combine(Root, "pdf"), paths.Pdfs);
        Assert.Equal(Path.Combine(Root, "backups"), paths.Backups);
    }
}
