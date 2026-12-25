namespace Ltx.Tests;

/// <summary>The short list of errors that is made from the output and the log of Tectonic.</summary>
public sealed class TectonicOutputTests
{
    private static IReadOnlyList<Problem> Parse(string output, string? log = null) => TectonicOutput.Parse(output, log);

    [Theory]
    [InlineData("error: main.tex:3: Missing $ inserted", "error", "main.tex", 3, "Missing $ inserted")]
    [InlineData("warning: chapters/one.tex:12: Overfull box: 3pt", "warning", "chapters/one.tex", 12, "Overfull box: 3pt")]
    [InlineData("error: ./-draft.tex:3: Bad", "error", "-draft.tex", 3, "Bad")]
    [InlineData(
        "error: main.tex:4: ! LaTeX Error: File `a.sty' not found.", "error", "main.tex", 4,
        "LaTeX Error: File `a.sty' not found.")]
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

    // Letters that the font does not have

    private static string Represent(string letter, int code) =>
        $"warning: could not represent character \"{letter}\" (0x{code:x}) in font \"ec-lmbx12\"\n"
        + "warning: you may need to load the `fontspec` package and use (e.g.) \\setmainfont to\n"
        + "warning: choose a different font that covers the unrepresentable character(s)\n";

    private static string Missing(int code) =>
        $"warning: main.tex:6: Missing character: There is no \uFFFD\uFFFD (\"{code:X}) in font ec-lmbx12!\n";

    private static Problem Letters(string list) =>
        new("error", null, null, $"These letters are missing in the PDF: {list}. Choose a font that has them.");

    [Fact]
    public void All_lines_about_missing_letters_become_one_error() =>
        Assert.Equal(Letters("ş"), Assert.Single(Parse(Represent("ş", 0x15F) + Missing(0x15F))));

    [Fact]
    public void Each_missing_letter_is_named_once_in_the_order_of_the_code_points() =>
        Assert.Equal(
            Letters("ğ İ ı ş"),
            Assert.Single(Parse(
                Represent("ş", 0x15F) + Represent("ı", 0x131) + Represent("ğ", 0x11F) + Represent("ş", 0x15F)
                + Represent("İ", 0x130))));

    [Fact]
    public void Letters_beyond_16_bits_are_sorted_by_code_point_too() =>
        Assert.Equal(
            Letters("\uFB01 \U0001D6FC"),
            Assert.Single(Parse(Represent("\U0001D6FC", 0x1D6FC) + Represent("\uFB01", 0xFB01))));

    [Fact]
    public void At_most_20_missing_letters_are_named()
    {
        var output = string.Concat(Enumerable.Range(0, 25).Reverse()
            .Select(i => Represent(((char)(0x100 + i)).ToString(), 0x100 + i)));
        var named = string.Join(' ', Enumerable.Range(0, 20).Select(i => (char)(0x100 + i)));

        Assert.Equal(Letters(named + " …"), Assert.Single(Parse(output)));
    }

    [Fact]
    public void The_letters_are_taken_from_the_lines_that_name_them() =>
        Assert.Equal(Letters("ş"), Assert.Single(Parse(Represent("ş", 0x15F) + Missing(0x131))));

    [Fact]
    public void Without_those_lines_the_letters_are_read_from_their_codes() =>
        Assert.Equal(Letters("ı ş"), Assert.Single(Parse(Missing(0x15F) + Missing(0x131) + Missing(0x15F))));

    [Fact]
    public void Missing_letters_come_after_the_errors_and_before_the_warnings() =>
        Assert.Equal(
            [
                new Problem("error", "main.tex", 3, "Bad"),
                Letters("ş"),
                new Problem("warning", null, null, "a font is missing"),
            ],
            Parse(Missing(0x15F) + "warning: a font is missing\nerror: main.tex:3: Bad\n"));

    [Fact]
    public void Missing_letters_are_listed_even_after_20_warnings()
    {
        var output = string.Concat(Enumerable.Range(1, 30).Select(i => $"warning: w{i}\n")) + Missing(0x15F);

        Assert.Equal(Letters("ş"), Parse(output)[0]);
    }

    // Messages that say nothing

    [Theory]
    [InlineData("warning: ")]
    [InlineData("warning: warnings were issued by the TeX engine; use --print and/or --keep-logs for details.")]
    [InlineData("warning: errors were issued by the TeX engine, but were ignored")]
    [InlineData("warning: TeX rerun seems needed, but stopping at 6 passes")]
    public void Empty_and_general_warnings_are_left_out(string line) => Assert.Empty(Parse(line + "\n"));

    [Fact]
    public void Other_warnings_that_mention_the_engine_are_kept() =>
        Assert.Single(Parse("warning: the TeX engine found an overfull box\n"));
}
