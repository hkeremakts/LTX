namespace Ltx.Tests;

/// <summary>No document may read files outside its project.</summary>
public sealed class BuildGuardTests
{
    private const string Outside = "The document reads a file outside the project.";

    [Theory]
    [InlineData(@"\input{/etc/passwd}")]
    [InlineData(@"\input /etc/passwd")]
    [InlineData(@"\input{../other}")]
    [InlineData(@"\input{chapters/../../other}")]
    [InlineData(@"\input{..\other}")]
    [InlineData(@"\include{C:/secret}")]
    [InlineData(@"\subfile{~/notes}")]
    [InlineData(@"\import{../up/}{file}")]
    [InlineData(@"\import{chapters/}{../file}")]
    [InlineData(@"\openin\reader=/etc/passwd")]
    [InlineData(@"\openin1=../secret.txt")]
    [InlineData(@"\includegraphics{../picture.png}")]
    [InlineData(@"\includegraphics[width=2cm]{/var/picture.png}")]
    [InlineData(@"\lstinputlisting[language=C]{../main.c}")]
    [InlineData(@"\verbatiminput{\\server\share\file}")]
    [InlineData(@"\bibliography{refs,../other}")]
    [InlineData(@"\addbibresource{C:\refs.bib}")]
    [InlineData(@"\InputIfFileExists{../x}{}{}")]
    [InlineData(@"\IfFileExists{/x}{yes}{no}")]
    [InlineData(@"\usepackage{amsmath,../mine}")]
    [InlineData(@"\RequirePackage[draft]{/tmp/mine}")]
    [InlineData(@"50\% done \input{../x}")]
    public void Command_with_a_path_outside_is_an_error(string line)
    {
        var problem = Assert.Single(BuildGuard.CheckSource("main.tex", line));

        Assert.Equal(new Problem("error", "main.tex", 1, Outside), problem);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"\input{chapters/one}")]
    [InlineData(@"\input{./one.tex}")]
    [InlineData(@"\includegraphics{pictures/a..b.png}")]
    [InlineData(@"\usepackage{amsmath,graphicx}")]
    [InlineData(@"\inputencoding{utf8}")]
    [InlineData(@"% \input{../x}")]
    [InlineData(@"text % \input{/etc/passwd}")]
    [InlineData(@"line\\% \input{../x}")]
    [InlineData(@"See ../x and /etc/passwd~here.")]
    public void Paths_inside_the_project_comments_and_plain_text_are_allowed(string line) =>
        Assert.Empty(BuildGuard.CheckSource("main.tex", line));

    [Fact]
    public void Error_names_the_file_and_the_line()
    {
        var problem = Assert.Single(BuildGuard.CheckSource("chapters/one.tex", "a\nb\n\\input{../x}\nc"));

        Assert.Equal("chapters/one.tex", problem.File);
        Assert.Equal(3, problem.Line);
    }

    [Theory]
    [InlineData("/data/builds/ab", "out/main.pdf: main.tex chapters/one.tex")]
    [InlineData("/data/builds/ab", "/data/builds/ab/out/main.pdf: /data/builds/ab/src/main.tex")]
    [InlineData("/data/my files/builds/ab", "/data/my files/builds/ab/out/main.pdf: /data/my files/builds/ab/src/a.tex")]
    [InlineData("/data/builds/ab", "/data/builds/ab/out/main.pdf: \\\n  /data/builds/ab/src/main.tex \\\n  /data/builds/ab/src/b.tex\n")]
    [InlineData(@"C:\data\builds\ab", @"C:\data\builds\ab\out\main.pdf: C:\data\builds\ab\src\main.tex")]
    [InlineData(@"C:\data\builds\ab", "C:/data/builds/ab/out/main.pdf: C:/data/builds/ab/src/main.tex")]
    [InlineData(@"C:\data\builds\ab", @"C:\data\builds\ab/out/main.pdf: C:\data\builds\ab/src/main.tex")]
    public void Files_of_the_build_folder_are_inside(string folder, string rules) =>
        Assert.False(BuildGuard.ReadsOutside(rules, folder), rules);

    [Theory]
    [InlineData("/data/builds/ab", "out/main.pdf: main.tex /etc/passwd")]
    [InlineData("/data/builds/ab", "out/main.pdf: ../../secret.txt")]
    [InlineData("/data/builds/ab", "out/main.pdf: /data/builds/ab/src/../../../secret.txt")]
    [InlineData("/data/builds/ab", "out/main.pdf: /data/builds/abc/src/main.tex")]
    [InlineData("/data/builds/ab", "out/main.pdf: \\\n  main.tex \\\n  /data/ltx.db")]
    [InlineData(@"C:\data\builds\ab", @"out/main.pdf: D:\secret.txt")]
    [InlineData(@"C:\data\builds\ab", @"out/main.pdf: C:\data\builds\ab\src\..\..\..\ltx.db")]
    [InlineData(@"C:\data\builds\ab", @"out/main.pdf: \\server\share\x")]
    public void Absolute_paths_and_parent_folders_are_outside(string folder, string rules) =>
        Assert.True(BuildGuard.ReadsOutside(rules, folder), rules);
}
