using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>
/// With the real program of tools/setup.sh and only the packages in its cache. Where the program is
/// missing, as in GitHub Actions, each test returns at once.
/// </summary>
public sealed class RealTectonicTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly bool _present;

    public RealTectonicTests()
    {
        var local = Path.Combine(TectonicTests.RepoRoot(), ".local");
        var program = Path.Combine(local, "tectonic", "tectonic");
        _present = File.Exists(program);
        _app.Settings["LTX_TECTONIC"] = program;
        _app.Settings["LTX_TECTONIC_CACHE"] = Path.Combine(local, "tectonic-cache");
    }

    public void Dispose() => _app.Dispose();

    private ProjectStore Store => _app.Services.GetRequiredService<ProjectStore>();

    private Builder Builder => _app.Services.GetRequiredService<Builder>();

    private static string Document(string body) =>
        $"\\documentclass{{article}}\n\\begin{{document}}\n{body}\n\\end{{document}}\n";

    private async Task<(BuildResult Result, string Project)> Build(string text, string name = "main.tex")
    {
        var project = Store.CreateProject("Paper");
        var main = name == "main.tex" ? project.MainFileId! : Store.CreateText(project.Id, name, "").Id;
        _app.Services.GetRequiredService<LiveDocs>()
            .Edit(main, "Ayşe", old => new TextEdit(0, old.Length, text));
        Store.SetMainFile(project.Id, main);
        var result = await Builder.Build(project.Id, "Ayşe").WaitAsync(TimeSpan.FromMinutes(3));
        return (result, project.Id);
    }

    private static string Listed(BuildResult result) => string.Join(" | ", result.Problems);

    [Theory]
    [InlineData("main.tex")]
    [InlineData("my paper.tex")]
    [InlineData("-draft.tex")]
    public async Task Document_becomes_a_PDF(string name)
    {
        if (!_present)
        {
            return;
        }

        var (result, project) = await Build(Document("Türkçe: ğüşıöç."), name);

        Assert.True(result.Ok, Listed(result));
        var head = File.ReadAllBytes(Builder.PdfFile(project)!)[..4];
        Assert.Equal("%PDF"u8.ToArray(), head);
    }

    [Fact]
    public async Task Undefined_command_is_reported_with_file_line_and_text()
    {
        if (!_present)
        {
            return;
        }

        var (result, _) = await Build(Document("\\foo"));

        Assert.False(result.Ok);
        var error = result.Problems[0];
        Assert.Equal(("error", "main.tex", 3), (error.Level, error.File, error.Line));
        Assert.Contains("Undefined control sequence", error.Message);
        Assert.Contains("\\foo", error.Message);
    }

    // The program of tools/tectonic: a file outside the project does not exist for a document.
    [Theory]
    [InlineData("\\up/\\up/\\up/")]
    [InlineData("ABSOLUTE/")]
    public async Task File_outside_the_project_opened_through_an_assembled_path_is_not_there(string path)
    {
        if (!_present)
        {
            return;
        }

        // The build folder is <data>/builds/<id>/src, so three levels up is the data folder.
        File.WriteAllText(Path.Combine(_app.DataDir, "secret.txt"), "FOREIGN\n");
        var (result, _) = await Build(Document($$"""
            \def\up{..}\def\root{{{_app.DataDir}}}
            \newread\reader
            \openin\reader={{path.Replace("ABSOLUTE", "\\root", StringComparison.Ordinal)}}secret.txt
            \ifeof\reader Hello\else \foundthefile \fi
            """));

        Assert.True(result.Ok, Listed(result));
    }

    [Theory]
    [InlineData("txt", "")]
    [InlineData("log", "")]
    [InlineData("log", "\\foo")]
    public async Task File_outside_the_project_is_not_written(string extension, string mistake)
    {
        if (!_present)
        {
            return;
        }

        var (result, project) = await Build(Document($$"""
            \def\up{..}\newwrite\writer
            \immediate\openout\writer=\up/\up/\up/written.{{extension}}
            \immediate\write\writer{text}\immediate\closeout\writer
            Hello {{mistake}}
            """));

        Assert.False(result.Ok);
        Assert.False(File.Exists(Path.Combine(_app.DataDir, "written." + extension)));
        Assert.Null(Builder.PdfFile(project));
    }

    // A failed run leaves no deps.mk, so its message must not carry the text either.
    [Fact]
    public async Task Foreign_text_does_not_get_out_through_an_error_message()
    {
        if (!_present)
        {
            return;
        }

        File.WriteAllText(Path.Combine(_app.DataDir, "secret.txt"), "FOREIGN\n");
        var (result, project) = await Build(Document("""
            \def\up{..}\newread\reader
            \openin\reader=\up/\up/\up/secret.txt
            \read\reader to\line
            \errmessage{\line}
            """));

        Assert.False(result.Ok);
        Assert.NotEmpty(result.Problems);
        Assert.DoesNotContain(result.Problems, one => one.Message.Contains("FOREIGN", StringComparison.Ordinal));
        Assert.Null(Builder.PdfFile(project));
    }

    [Theory]
    [InlineData("\\input{nothere}", "LaTeX Error: File 'nothere.tex' not found")]
    [InlineData("\\begin{foo}", "LaTeX Error: Environment foo undefined")]
    [InlineData("a_b", "Missing $ inserted")]
    public async Task Usual_mistake_keeps_its_message(string body, string message)
    {
        if (!_present)
        {
            return;
        }

        var (result, _) = await Build(Document(body));

        var error = Assert.Single(result.Problems);
        Assert.Equal(("main.tex", 3), (error.File, error.Line));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Document_that_asks_for_terminal_input_fails_without_waiting()
    {
        if (!_present)
        {
            return;
        }

        var (result, _) = await Build(Document("\\read-1 to\\answer"));

        Assert.False(result.Ok);
        Assert.NotEmpty(result.Problems);
    }

    [Theory]
    [InlineData("\\def\\again{\\again}\\again")]
    [InlineData("\\newwrite\\file\\immediate\\openout\\file=big.txt\n\\def\\again{\\immediate\\write\\file{xxxxxxxx}\\again}\\again")]
    public async Task Endless_document_is_stopped_by_the_limit(string body)
    {
        if (!_present)
        {
            return;
        }

        var folder = Directory.CreateDirectory(Path.Combine(_app.DataDir, "endless", "src")).Parent!.FullName;
        File.WriteAllText(Path.Combine(folder, "src", "main.tex"), Document(body));

        var run = await _app.Services.GetRequiredService<Tectonic>()
            .Run(folder, "main.tex", TimeSpan.FromSeconds(8), CancellationToken.None)
            .WaitAsync(TimeSpan.FromMinutes(1));

        Assert.NotNull(run.Stopped);
    }
}
