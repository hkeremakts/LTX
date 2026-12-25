using System.Text;

namespace Ltx.Tests;

/// <summary>Which files are text, and which are shown in the browser.</summary>
public sealed class FileKindTests
{
    private const int LongestText = 2_000_000;

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static void IsBinary(string path, byte[] data)
    {
        Assert.False(FileKind.TryText(path, data, out var text), $"{path} must be binary.");
        Assert.Equal("", text);
    }

    [Theory]
    [InlineData(".tex")]
    [InlineData(".bib")]
    [InlineData(".sty")]
    [InlineData(".cls")]
    [InlineData(".bst")]
    [InlineData(".bbx")]
    [InlineData(".cbx")]
    [InlineData(".lbx")]
    [InlineData(".def")]
    [InlineData(".cfg")]
    [InlineData(".clo")]
    [InlineData(".ltx")]
    [InlineData(".tikz")]
    [InlineData(".md")]
    [InlineData(".txt")]
    [InlineData(".csv")]
    [InlineData(".dat")]
    public void Listed_ending_with_UTF_8_bytes_is_text_in_any_case(string ending)
    {
        foreach (var path in new[] { "d/a" + ending, "d/A" + ending.ToUpperInvariant() })
        {
            Assert.True(FileKind.TryText(path, Utf8("ğ x"), out var text), $"{path} must be text.");
            Assert.Equal("ğ x", text);
        }
    }

    [Theory]
    [InlineData("a.png")]
    [InlineData("a.pdf")]
    [InlineData("a.zip")]
    [InlineData("a.svg")]
    [InlineData("a.html")]
    [InlineData("tex")]
    [InlineData("a.tex.bak")]
    public void Other_ending_is_binary(string path) => IsBinary(path, Utf8("plain"));

    [Fact]
    public void Empty_file_with_a_text_ending_is_an_empty_text()
    {
        Assert.True(FileKind.TryText("a.tex", [], out var text));
        Assert.Equal("", text);
    }

    [Fact]
    public void Byte_order_mark_is_removed()
    {
        Assert.True(FileKind.TryText("a.tex", [0xEF, 0xBB, 0xBF, (byte)'a'], out var text));
        Assert.Equal("a", text);
    }

    [Fact]
    public void Line_endings_become_line_feed()
    {
        Assert.True(FileKind.TryText("a.tex", Utf8("a\r\nb\rc\n"), out var text));
        Assert.Equal("a\nb\nc\n", text);
    }

    [Fact]
    public void Bytes_that_are_not_UTF_8_are_binary() => IsBinary("a.tex", [(byte)'a', 0xFE, (byte)'b']);

    [Fact]
    public void NUL_makes_a_file_binary() => IsBinary("a.tex", Utf8("a\0b"));

    [Fact]
    public void Text_limit_counts_characters_after_the_line_endings_are_normalised()
    {
        var longest = new string('a', LongestText);

        Assert.True(FileKind.TryText("a.txt", Utf8(longest), out _));
        Assert.True(FileKind.TryText("a.txt", Utf8(longest[1..] + "\r\n"), out _));
        IsBinary("a.txt", Utf8(longest + "a"));
    }

    [Theory]
    [InlineData("a.png", "image/png")]
    [InlineData("d/a.PNG", "image/png")]
    [InlineData("a.jpg", "image/jpeg")]
    [InlineData("a.JPEG", "image/jpeg")]
    [InlineData("a.gif", "image/gif")]
    [InlineData("a.webp", "image/webp")]
    [InlineData("a.svg", null)]
    [InlineData("a.html", null)]
    [InlineData("a.pdf", null)]
    [InlineData("a.tex", null)]
    [InlineData("png", null)]
    [InlineData("a.png.html", null)]
    public void Only_the_four_image_types_are_previewed(string path, string? type) =>
        Assert.Equal(type, FileKind.PreviewType(path));
}
