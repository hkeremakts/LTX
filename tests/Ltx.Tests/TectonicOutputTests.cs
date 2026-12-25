namespace Ltx.Tests;

/// <summary>The short list of errors that is made from the output and the log of Tectonic.</summary>
public sealed class TectonicOutputTests
{
    private static IReadOnlyList<Problem> Parse(string output, string? log = null) => TectonicOutput.Parse(output, log);

    [Theory]
    [InlineData("error: main.tex:3: Missing $ inserted", "error", "main.tex", 3, "Missing $ inserted")]
    [InlineData("warning: chapters/one.tex:12: Overfull box: 3pt", "warning", "chapters/one.tex", 12, "Overfull box: 3pt")]
    [InlineData("error: ./-draft.tex:3: Bad", "error", "-draft.tex", 3, "Bad")]
    [InlineData("error: something went wrong", "error", null, null, "something went wrong")]
    [InlineData("warning: a font is missing", "warning", null, null, "a font is missing")]
    public void Line_of_the_output_becomes_a_problem(
        string output, string level, string? file, int? line, string message) =>
        Assert.Equal(new Problem(level, file, line, message), Assert.Single(Parse(output)));

    [Fact]
    public void Windows_line_ends_are_understood() =>
        Assert.Equal(
            new Problem("error", "main.tex", 3, "Bad"), Assert.Single(Parse("error: main.tex:3: Bad\r\n")));

    [Fact]
    public void Other_lines_and_the_halting_notice_are_left_out() =>
        Assert.Empty(Parse(
            "note: Running TeX ...\nerror: halted on potentially-recoverable error as specified\nsome text\n"
            + "error: something bad happened inside XeTeX; its output follows:\n"
            + "error: the XeTeX engine had an unrecoverable error\n"));

    [Fact]
    public void Empty_output_has_no_problems() => Assert.Empty(Parse(""));

    [Fact]
    public void First_error_gets_the_text_of_its_line_from_the_log()
    {
        var problems = Parse(
            "error: main.tex:3: Undefined control sequence\nerror: main.tex:5: Missing $ inserted\n",
            "! Undefined control sequence.\nl.3 \\foo\n        \n! Missing $ inserted.\nl.5 a_\n");

        Assert.Equal(
            ["Undefined control sequence: \\foo", "Missing $ inserted"],
            problems.Select(one => one.Message).ToList());
    }

    [Fact]
    public void At_most_80_characters_of_the_log_line_are_added()
    {
        var problem = Assert.Single(Parse("error: main.tex:3: Bad", $"l.3 {new string('a', 200)}\n"));

        Assert.Equal("Bad: " + new string('a', 80), problem.Message);
    }

    [Theory]
    [InlineData("could not open /srv/ltx-data/builds/ab12/src/foo.sty", "foo.sty")]
    [InlineData("cannot open:/srv/ltx-data/builds/ab12/src/foo.sty", "cannot open:foo.sty")]
    [InlineData("see https://example.org/a/b", "https://example.org/a/b")]
    [InlineData(@"could not open C:\Inetpub\vhosts\x\ltx-data\tools\cache\foo.sty", "foo.sty")]
    [InlineData("could not open `C:/Inetpub/vhosts/x/ltx-data/tools/cache/foo.sty'", "foo.sty")]
    public void Server_paths_are_removed(string text, string kept)
    {
        var problem = Assert.Single(Parse($"error: {text}"));

        Assert.Contains(kept, problem.Message);
        Assert.DoesNotContain("ltx-data", problem.Message);
    }

    [Fact]
    public void Server_path_before_the_line_number_is_removed()
    {
        var problem = Assert.Single(Parse("error: /srv/ltx-data/builds/ab12/src/main.tex:3: Bad"));

        Assert.Equal(new Problem("error", "main.tex", 3, "Bad"), problem);
    }

    [Fact]
    public void Same_problem_is_listed_once() =>
        Assert.Single(Parse("error: main.tex:3: Bad\nerror: main.tex:3: Bad\n"));

    [Fact]
    public void Errors_come_before_warnings() =>
        Assert.Equal(
            ["error", "error", "warning"],
            Parse("warning: a\nerror: b\nerror: c\n").Select(one => one.Level).ToList());

    [Fact]
    public void At_most_20_errors_and_20_warnings_are_listed()
    {
        var output = string.Concat(Enumerable.Range(1, 30).Select(i => $"warning: w{i}\nerror: e{i}\n"));

        var problems = Parse(output);

        Assert.Equal(20, problems.Count(one => one.Level == "error"));
        Assert.Equal(20, problems.Count(one => one.Level == "warning"));
        Assert.Equal("e1", problems[0].Message);
    }

    [Fact]
    public void Message_is_cut_at_300_characters()
    {
        var problem = Assert.Single(Parse($"error: {new string('a', 1000)}"));

        Assert.Equal(300, problem.Message.Length);
    }

    private static readonly Dictionary<string, string> Texts = new()
    {
        ["main.tex"] = "\\documentclass{article}\n\\usepackage{nopkg}\n\\begin{document}\nHello \\foo\n"
            + "\\begin{center} \\input{nothere}\n\\end{document}\n",
        ["parts/one.tex"] = "\\textbf{x",
    };

    private static IReadOnlyList<Problem> Unlisted(string output, string? log = null) =>
        TectonicOutput.ParseUnlisted(output, log, Texts);

    [Theory]
    [InlineData("Missing $ inserted", "Missing $ inserted")]
    [InlineData("Too many }'s", "Too many }'s")]
    [InlineData("! LaTeX Error: File `nopkg.sty' not found.", "LaTeX Error: File 'nopkg.sty' not found")]
    [InlineData("! LaTeX Error: File `nothere.tex' not found.", "LaTeX Error: File 'nothere.tex' not found")]
    [InlineData("LaTeX Error: Environment center undefined.", "LaTeX Error: Environment center undefined")]
    [InlineData(
        "LaTeX Error: \\begin{center} on input line 5 ended by \\end{document}.",
        "LaTeX Error: \\begin{center} on input line 5 ended by \\end{document}")]
    [InlineData("You can't use `\\foo' in vertical mode.", "You can't use '\\foo' in vertical mode")]
    public void Known_message_about_the_project_is_shown_without_the_list_of_read_files(string text, string shown) =>
        Assert.Equal(
            new Problem("error", "main.tex", 4, shown), Assert.Single(Unlisted($"error: main.tex:4: {text}\n")));

    [Theory]
    [InlineData("FOREIGN")]
    [InlineData("Missing $ inserted FOREIGN")]
    [InlineData("LaTeX Error: File `FOREIGN' not found.")]
    [InlineData("LaTeX Error: File `FOREIGN.nopkg' not found.")]
    [InlineData("LaTeX Error: File `nopkg.FOREIGN' not found.")]
    [InlineData("LaTeX Error: Environment FOREIGN undefined.")]
    [InlineData("LaTeX Error: \\begin{center} on input line 987654 ended by \\end{document}.")]
    [InlineData("LaTeX Error: \\begin{center} on input line 5 ended by \\end{FOREIGN}.")]
    [InlineData("File ended while scanning use of \\FOREIGN ")]
    [InlineData("Package nopkg Error: FOREIGN.")]
    public void Any_other_message_is_hidden_without_the_list_of_read_files(string text) =>
        Assert.Equal(
            new Problem("error", "main.tex", 4, TectonicOutput.Hidden),
            Assert.Single(Unlisted($"error: main.tex:4: {text}\n", "l.4 FOREIGN\n")));

    [Theory]
    [InlineData("FOREIGN.tex:4")]
    [InlineData("main.tex:987654")]
    [InlineData("main.tex:0")]
    public void Unknown_place_is_not_shown_without_the_list_of_read_files(string place) =>
        Assert.Equal(
            new Problem("error", null, null, "Missing $ inserted"),
            Assert.Single(Unlisted($"error: {place}: Missing $ inserted\n")));

    [Fact]
    public void Only_the_first_error_is_shown_without_the_list_of_read_files()
    {
        var problem = Assert.Single(Unlisted(
            "warning: main.tex:1: FOREIGN\nerror: !File ended while scanning use of \\textbf \n"
            + "error: something bad happened inside XeTeX; its output follows:\nerror: FOREIGN\n"));

        Assert.Equal(new Problem("error", null, null, "File ended while scanning use of \\textbf"), problem);
        Assert.Empty(Unlisted("warning: main.tex:1: FOREIGN\n"));
    }

    [Theory]
    [InlineData("l.4 Hello \\foo", "Undefined control sequence: Hello \\foo")]
    [InlineData("l.4 ...lo \\foo", "Undefined control sequence: ")]
    [InlineData("l.4 FOREIGN \\foo", "Undefined control sequence")]
    [InlineData("l.4 \\documentclass", "Undefined control sequence")]
    public void Log_text_is_added_only_if_it_stands_in_that_line_of_the_project(string log, string shown)
    {
        var message = Assert.Single(
            Unlisted("error: main.tex:4: Undefined control sequence\n", log + "\n")).Message;

        Assert.StartsWith(shown, message, StringComparison.Ordinal);
        Assert.Equal(shown.Contains(':', StringComparison.Ordinal), message.EndsWith("\\foo", StringComparison.Ordinal));
    }
}
