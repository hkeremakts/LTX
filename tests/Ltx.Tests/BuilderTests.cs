using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ltx.Tests;

/// <summary>Building a project, with a shell script in the place of Tectonic.</summary>
public sealed class BuilderTests : IDisposable
{
    private const string Outside = "The document reads a file outside the project.";
    private const string Silent = "The build failed without a message.";

    private readonly FakeTectonic _fake = new();
    private readonly TestApp _app = new();

    public BuilderTests() => _app.Settings["LTX_TECTONIC"] = _fake.Program;

    public void Dispose()
    {
        _fake.Release();
        _app.Dispose();
        _fake.Dispose();
    }

    private ProjectStore Store => _app.Services.GetRequiredService<ProjectStore>();

    private Builder Builder => _app.Services.GetRequiredService<Builder>();

    private AppPaths Paths => _app.Services.GetRequiredService<AppPaths>();

    private Project NewProject(string name = "Paper") => Store.CreateProject(name);

    private Task<BuildResult> Build(Project project) =>
        Builder.Build(project.Id, "Ayşe").WaitAsync(TimeSpan.FromSeconds(60));

    private string Pdf(Project project) => File.ReadAllText(Builder.PdfFile(project.Id)!);

    private void Write(Project project, string text) =>
        _app.Services.GetRequiredService<LiveDocs>()
            .Edit(project.MainFileId!, "Ayşe", old => new TextEdit(0, old.Length, text));

    private void AssertNoBuildFolderLeft() => Assert.True(
        !Directory.Exists(Paths.Builds) || Directory.GetFileSystemEntries(Paths.Builds).Length == 0,
        "The build folder was not deleted.");

    private async Task Calls(int count)
    {
        var watch = Stopwatch.StartNew();
        while (_fake.Calls.Count < count)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"Waited in vain for {count} runs.");
            await Task.Delay(20);
        }
    }

    private static string Line(string call, string file, int index) =>
        File.ReadAllLines(Path.Combine(call, file))[index];

    [Fact]
    public async Task Successful_build_stores_the_PDF_and_tells_who_built_when()
    {
        var project = NewProject();
        Write(project, "hello");
        _app.Clock.Advance(TimeSpan.FromMinutes(5));

        var result = await Build(project);

        Assert.True(result.Ok);
        Assert.True(result.HasPdf);
        Assert.Equal("Ayşe", result.By);
        Assert.Equal(_app.Now(), result.At);
        Assert.True(result.Milliseconds >= 0);
        Assert.Empty(result.Problems);
        Assert.Equal(Path.Combine(Paths.Pdfs, project.Id + ".pdf"), Builder.PdfFile(project.Id));
        Assert.Equal("%PDF hello", Pdf(project));
        AssertNoBuildFolderLeft();
    }

    [Fact]
    public async Task All_files_of_the_project_are_in_the_build_with_their_newest_text()
    {
        var project = NewProject();
        Write(project, "newest");
        Store.CreateText(project.Id, "chapters/one.tex", "Türkçe ğüş");
        Store.CreateBinary(project.Id, "pictures/a.png", [1, 2, 3]);

        await Build(project);

        var files = Path.Combine(Assert.Single(_fake.Calls), "files");
        Assert.Equal("newest", File.ReadAllText(Path.Combine(files, "main.tex")));
        Assert.Equal("Türkçe ğüş", File.ReadAllText(Path.Combine(files, "chapters", "one.tex")));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(files, "pictures", "a.png")));
    }

    [Fact]
    public async Task Program_gets_exactly_these_arguments_folders_and_no_input()
    {
        var project = NewProject();

        await Build(project);

        var call = Assert.Single(_fake.Calls);
        var args = File.ReadAllLines(Path.Combine(call, "args"));
        var work = Line(call, "pwd", 0);
        Assert.EndsWith("/src", work);
        var build = args[5][..^"/out".Length];
        Assert.EndsWith(build.Split('/')[^1] + "/src", work);
        Assert.StartsWith(Paths.Builds + "/", build);
        Assert.Equal(
            [
                "-X", "compile", "--untrusted", "--keep-logs", "--outdir", build + "/out",
                "--makefile-rules", build + "/out/deps.mk", "main.tex",
            ],
            args);
        Assert.False(File.Exists(Path.Combine(call, "stdin")), "Standard input must be closed.");

        var env = File.ReadAllLines(Path.Combine(call, "env"));
        var home = Path.Combine(Paths.Tools, "home");
        Assert.Contains($"HOME={home}", env);
        Assert.Contains($"USERPROFILE={home}", env);
        Assert.Contains($"APPDATA={Path.Combine(home, "AppData", "Roaming")}", env);
        Assert.Contains($"LOCALAPPDATA={Path.Combine(home, "AppData", "Local")}", env);
        Assert.Contains($"TECTONIC_CACHE_DIR={Path.Combine(Paths.Tools, "cache")}", env);
        Assert.True(Directory.Exists(Path.Combine(home, "AppData", "Roaming")));
        Assert.True(Directory.Exists(Path.Combine(home, "AppData", "Local")));
        Assert.True(Directory.Exists(Path.Combine(Paths.Tools, "cache")));
    }

    [Fact]
    public async Task Set_cache_folder_is_used_outside_Windows()
    {
        var cache = Path.Combine(_app.DataDir, "my-cache");
        _app.Settings["LTX_TECTONIC_CACHE"] = cache;

        await Build(NewProject());

        Assert.Contains($"TECTONIC_CACHE_DIR={cache}", File.ReadAllLines(Path.Combine(_fake.Calls[0], "env")));
    }

    [Theory]
    [InlineData("my paper.tex", "my paper.tex")]
    [InlineData("-draft.tex", "./-draft.tex")]
    public async Task Main_file_name_with_spaces_or_a_leading_dash_is_one_safe_argument(string name, string argument)
    {
        var project = NewProject();
        Store.SetMainFile(project.Id, Store.CreateText(project.Id, name, "x").Id);

        var result = await Build(project);

        Assert.True(result.Ok);
        Assert.Equal(argument, File.ReadAllLines(Path.Combine(_fake.Calls[0], "args"))[^1]);
    }

    [Fact]
    public async Task Every_build_has_its_own_new_folder()
    {
        var project = NewProject();

        await Build(project);
        await Build(project);

        Assert.NotEqual(Line(_fake.Calls[0], "pwd", 0), Line(_fake.Calls[1], "pwd", 0));
    }

    [Fact]
    public async Task Without_a_main_file_the_program_is_not_started()
    {
        var project = NewProject();
        Store.Delete(project.MainFileId!);

        var result = await Build(project);

        Assert.False(result.Ok);
        Assert.Equal(new Problem("error", null, null, "Choose a main file first."), Assert.Single(result.Problems));
        Assert.Empty(_fake.Calls);
    }

    [Fact]
    public async Task Path_outside_in_any_source_file_stops_the_build_before_it_starts()
    {
        var project = NewProject();
        Store.CreateText(project.Id, "chapters/one.tex", "a\n\\input{../../x}\n");

        var result = await Build(project);

        Assert.False(result.Ok);
        Assert.Equal(new Problem("error", "chapters/one.tex", 2, Outside), Assert.Single(result.Problems));
        Assert.Empty(_fake.Calls);
    }

    [Fact]
    public async Task Failed_build_lists_the_errors_and_keeps_the_last_good_PDF()
    {
        var project = NewProject();
        Write(project, "good");
        await Build(project);
        Write(project, "one\ntwo\nthree");
        _fake.Do("echo 'error: main.tex:3: Missing $ inserted'; printf 'x' > \"$out/$stem.pdf\"; exit 1");

        var result = await Build(project);

        Assert.False(result.Ok);
        Assert.True(result.HasPdf);
        Assert.Equal(new Problem("error", "main.tex", 3, "Missing $ inserted"), Assert.Single(result.Problems));
        Assert.Equal("%PDF good", Pdf(project));
        AssertNoBuildFolderLeft();
    }

    [Fact]
    public async Task Successful_build_replaces_the_PDF_while_it_is_being_read()
    {
        var project = NewProject();
        Write(project, "old");
        await Build(project);
        await using var reader = new FileStream(
            Builder.PdfFile(project.Id)!, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Write(project, "new");

        var result = await Build(project);

        Assert.True(result.Ok);
        Assert.Equal("%PDF new", Pdf(project));
    }

    [Theory]
    [InlineData("exit 1")]
    [InlineData("printf 'a: b\\n' > \"$deps\"")] // exit code 0, no PDF
    [InlineData(": > \"$out/$stem.pdf\"; printf 'a: b\\n' > \"$deps\"")] // an empty PDF
    public async Task Failure_without_a_message_still_gives_one_error(string script)
    {
        var project = NewProject();
        _fake.Do(script);

        var result = await Build(project);

        Assert.False(result.Ok);
        Assert.False(result.HasPdf);
        Assert.Null(Builder.PdfFile(project.Id));
        Assert.Equal(new Problem("error", null, null, Silent), Assert.Single(result.Problems));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Reading_outside_throws_away_PDF_and_output(int exitCode)
    {
        var project = NewProject();
        Write(project, "good");
        await Build(project);
        _fake.Do(FakeTectonic.Pdf + """
            echo 'warning: FOREIGN'
            echo 'FOREIGN' > "$out/$stem.log"
            printf '%s: %s\n' "$out/$stem.pdf" "$build/src/../../../secret.txt" > "$deps"

            """ + $"exit {exitCode}");
        Write(project, "stolen");

        var result = await Build(project);

        Assert.False(result.Ok);
        Assert.Equal(new Problem("error", null, null, Outside), Assert.Single(result.Problems));
        Assert.Equal("%PDF good", Pdf(project));
        AssertNoBuildFolderLeft();
    }

    [Fact]
    public async Task Successful_run_without_the_list_of_read_files_counts_as_reading_outside()
    {
        var project = NewProject();
        _fake.Do(FakeTectonic.Pdf);

        var result = await Build(project);

        Assert.False(result.Ok);
        Assert.Equal(Outside, Assert.Single(result.Problems).Message);
        Assert.Null(Builder.PdfFile(project.Id));
    }

    [Fact]
    public async Task Log_adds_the_line_of_the_first_error_and_nothing_else_of_it_is_sent()
    {
        var project = NewProject();
        Write(project, "one\ntwo\n\\foo");
        _fake.Do("""
            echo 'error: main.tex:3: Undefined control sequence'
            printf 'SECRETLOG\nl.3 \\foo\nSECRETLOG\n' > "$out/$stem.log"
            exit 1
            """);

        var result = await Build(project);

        var problem = Assert.Single(result.Problems);
        Assert.Equal("Undefined control sequence: \\foo", problem.Message);
    }

    [Theory]
    [InlineData("time", "The build took too long and was stopped.")]
    [InlineData("size", "The build wrote too much and was stopped.")]
    [InlineData("memory", "The build needed too much memory and was stopped.")]
    public void Stopped_build_says_why(string stopped, string message) =>
        Assert.Equal(new Problem("error", null, null, message), Builder.StoppedProblem(stopped));

    [Fact]
    public async Task Build_that_writes_too_much_fails_with_that_reason()
    {
        var project = NewProject();
        _fake.Do("dd if=/dev/zero of=\"$out/big\" bs=1048576 count=101 2>/dev/null; sleep 60");

        var result = await Build(project);

        Assert.False(result.Ok);
        Assert.Contains(Builder.StoppedProblem("size"), result.Problems);
        AssertNoBuildFolderLeft();
    }

    [Fact]
    public async Task First_build_of_a_server_may_take_10_minutes_later_ones_180_seconds()
    {
        var project = NewProject();
        var warm = Path.Combine(Paths.Tools, "warm");
        _fake.Do("exit 1");
        Assert.Equal(TimeSpan.FromMinutes(10), Builder.Limit);

        await Build(project);
        Assert.False(File.Exists(warm), "A failed build must not count.");
        _fake.Succeed();
        await Build(project);

        Assert.True(File.Exists(warm));
        Assert.Equal(TimeSpan.FromSeconds(180), Builder.Limit);
    }

    [Fact]
    public async Task Missing_program_is_one_error_that_says_what_to_do()
    {
        _app.Settings["LTX_TECTONIC"] = Path.Combine(_app.DataDir, "nothing");

        var result = await Build(NewProject());

        Assert.False(result.Ok);
        var problem = Assert.Single(result.Problems);
        Assert.Contains("Run tools/setup.sh", problem.Message);
        Assert.DoesNotContain(_app.DataDir, problem.Message);
        AssertNoBuildFolderLeft();
    }

    [Fact]
    public async Task Program_that_cannot_start_names_the_step_and_code_and_is_logged()
    {
        var broken = Path.Combine(_app.DataDir, "broken");
        File.WriteAllText(broken, "not a program"); // without the right to run it
        _app.Settings["LTX_TECTONIC"] = broken;

        var result = await Build(NewProject());

        Assert.False(result.Ok);
        var problem = Assert.Single(result.Problems);
        Assert.Contains("start", problem.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("13", problem.Message); // "permission denied"
        Assert.DoesNotContain(_app.DataDir, problem.Message);
        Assert.NotEmpty(_app.Services.GetRequiredService<RecentErrors>().List());
        AssertNoBuildFolderLeft();
    }

    [Fact]
    public async Task Unknown_project_is_not_found()
    {
        var error = await Assert.ThrowsAsync<StoreException>(() => Builder.Build("nothing", "Ayşe"));

        Assert.Equal("not_found", error.Code);
        Assert.Equal("Not found. It may have been deleted.", error.Message);
    }

    [Fact]
    public async Task Last_result_survives_a_restart()
    {
        var project = NewProject();
        Assert.Null(Builder.Last(project.Id));
        Assert.Null(Builder.PdfFile(project.Id));
        _fake.Do("echo 'error: main.tex:3: Missing $ inserted'; exit 1");
        var result = await Build(project);

        using var later = new TestApp(_app);
        var last = later.Services.GetRequiredService<Builder>().Last(project.Id);

        Assert.NotNull(last);
        Assert.Equal((result.Ok, result.At, result.By, result.HasPdf), (last.Ok, last.At, last.By, last.HasPdf));
        Assert.Equal(result.Problems, last.Problems);
        Assert.Equal(1L, later.Sql($"SELECT count(*) FROM settings WHERE key = 'build:{project.Id}'"));
    }

    [Fact]
    public async Task Ten_quick_clicks_give_two_builds_and_the_second_has_the_newest_text()
    {
        var project = NewProject();
        Write(project, "first");
        _fake.SucceedWhenReleased();
        var running = Builder.Build(project.Id, "Ayşe");
        await Calls(1);
        Write(project, "second");

        var waiting = Enumerable.Range(0, 9).Select(_ => Builder.Build(project.Id, "Ali")).ToList();
        await Task.Delay(300);
        Assert.Single(_fake.Calls);
        Assert.False(running.IsCompleted);
        Assert.All(waiting, one => Assert.False(one.IsCompleted));
        _fake.Release();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        var results = await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(2, _fake.Calls.Count);
        Assert.All(results, one => Assert.Same(results[0], one));
        Assert.Equal("%PDF second", Pdf(project));
    }

    [Fact]
    public async Task Two_projects_build_at_the_same_time_and_a_third_waits()
    {
        var projects = new[] { NewProject("A"), NewProject("B"), NewProject("C") };
        _fake.SucceedWhenReleased();

        var builds = projects.Select(project => Builder.Build(project.Id, "Ayşe")).ToList();
        await Calls(2);
        await Task.Delay(500);
        Assert.Equal(2, _fake.Calls.Count);
        _fake.Release();
        var results = await Task.WhenAll(builds).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.All(results, one => Assert.True(one.Ok));
        Assert.Equal(3, _fake.Calls.Count);
    }

    [Fact]
    public async Task Project_deleted_during_its_build_gets_no_PDF()
    {
        var project = NewProject();
        _fake.SucceedWhenReleased();
        var build = Builder.Build(project.Id, "Ayşe");
        await Calls(1);

        Store.DeleteProject(project.Id);
        _fake.Release();

        var error = await Assert.ThrowsAsync<StoreException>(() => build.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal("not_found", error.Code);
        Assert.False(File.Exists(Path.Combine(Paths.Pdfs, project.Id + ".pdf")));
        AssertNoBuildFolderLeft();
    }

    [Fact]
    public async Task Stopping_the_app_stops_a_running_build()
    {
        var project = NewProject();
        _fake.Do("sleep 60");
        var build = Builder.Build(project.Id, "Ayşe");
        await Calls(1);

        _app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        var first = await Task.WhenAny(build, Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.True(first == build, "The build goes on although the app is stopping.");
    }

    [Fact]
    public async Task Old_leftovers_are_deleted_at_the_start_and_nothing_else()
    {
        _app.Clock.SetUtcNow(DateTimeOffset.UtcNow); // the age of a folder is real time
        var builds = Path.Combine(_app.DataDir, "builds");
        var old = Directory.CreateDirectory(Path.Combine(builds, "old", "src")).Parent!;
        File.WriteAllText(Path.Combine(old.FullName, "src", "main.tex"), "x");
        var young = Directory.CreateDirectory(Path.Combine(builds, "young"));
        var other = Directory.CreateDirectory(Path.Combine(_app.DataDir, "other"));
        var before = DateTime.UtcNow.AddHours(-2);
        Directory.SetLastWriteTimeUtc(old.FullName, before);
        Directory.SetLastWriteTimeUtc(other.FullName, before);

        _ = _app.Services; // starts the app
        var watch = Stopwatch.StartNew();
        while (Directory.Exists(old.FullName) && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(50);
        }

        Assert.False(Directory.Exists(old.FullName), "The old build folder is still there.");
        Assert.True(Directory.Exists(young.FullName));
        Assert.True(Directory.Exists(other.FullName));
    }

    // Letters that the font does not have

    private const string MissingLetter = """
        cat <<'END'
        warning: could not represent character "ş" (0x15f) in font "ec-lmbx12"
        warning: you may need to load the `fontspec` package and use (e.g.) \setmainfont to
        warning: choose a different font that covers the unrepresentable character(s)
        warning: main.tex:6: Missing character: There is no �� ("15F) in font ec-lmbx12!
        END

        """;

    private const string NoT1 = "These letters are missing in the PDF: ş. Choose a font that has them.";

    private const string WithT1 =
        "These letters are missing in the PDF: ş. Remove \\usepackage[T1]{fontenc}; it is not needed here.";

    [Theory]
    [InlineData("\\usepackage[T1]{fontenc}")]
    [InlineData("\\usepackage[OT1, T1]{fontenc}")]
    [InlineData("\\RequirePackage[T1]{fontenc} % for the accents")]
    public async Task Missing_letters_point_at_the_line_that_loads_T1_and_the_PDF_is_kept(string load)
    {
        var project = NewProject();
        Write(project, $"\\documentclass{{article}}\n{load}\nşş");
        _fake.Do(MissingLetter + FakeTectonic.Pdf + FakeTectonic.Deps);

        var result = await Build(project);

        Assert.True(result.Ok);
        Assert.True(result.HasPdf);
        Assert.Equal(new Problem("error", "main.tex", 2, WithT1), Assert.Single(result.Problems));
    }

    [Fact]
    public async Task The_line_that_loads_T1_may_be_in_another_file_of_the_project()
    {
        var project = NewProject();
        Store.CreateText(project.Id, "style/own.sty", "% a style\n\n\\RequirePackage[T1]{fontenc}\n");
        _fake.Do(MissingLetter + FakeTectonic.Pdf + FakeTectonic.Deps);

        var result = await Build(project);

        Assert.Equal(new Problem("error", "style/own.sty", 3, WithT1), Assert.Single(result.Problems));
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("% \\usepackage[T1]{fontenc}")]
    [InlineData("100\\% \\usepackage[OT1]{fontenc}")]
    [InlineData("\\usepackage{aPackageThatLoadsFontenc}")]
    public async Task Without_a_line_that_loads_T1_the_entry_has_no_place(string text)
    {
        var project = NewProject();
        Write(project, text);
        _fake.Do(MissingLetter + FakeTectonic.Pdf + FakeTectonic.Deps);

        var result = await Build(project);

        Assert.True(result.Ok);
        Assert.Equal(new Problem("error", null, null, NoT1), Assert.Single(result.Problems));
    }

    [Fact]
    public async Task Failed_build_with_only_missing_letters_still_says_that_it_had_no_message()
    {
        var project = NewProject();
        _fake.Do(MissingLetter + "exit 1");

        var result = await Build(project);

        Assert.False(result.Ok);
        Assert.Equal([Silent, NoT1], result.Problems.Select(one => one.Message).ToList());
    }
}
