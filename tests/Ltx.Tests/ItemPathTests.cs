namespace Ltx.Tests;

/// <summary>Which names and paths are allowed.</summary>
public sealed class ItemPathTests
{
    private const string Empty = "A name cannot be empty.";
    private const string Dots = "A name cannot be . or ..";
    private const string Control = "A name cannot contain control characters.";
    private const string Forbidden = "A name cannot contain < > : \" \\ | ? *";
    private const string LeadingSpace = "A name cannot start with a space.";
    private const string TrailingSpaceOrDot = "A name cannot end with a space or a dot.";
    private const string Reserved = "Windows reserves this name.";

    private static void Refused(string path, string message)
    {
        var error = Assert.Throws<StoreException>(() => ItemPath.Clean(path));

        Assert.Equal("bad_name", error.Code);
        Assert.Equal(message, error.Message);
    }

    [Theory]
    [InlineData("main.tex")]
    [InlineData("chapters/one/intro.tex")]
    [InlineData("Ödev için notlar/şekil 1.png")]
    [InlineData(".latexmkrc")]
    [InlineData("console.tex")]
    [InlineData("COM0")]
    public void Allowed_path_is_returned_unchanged(string path)
    {
        Assert.Equal(path, ItemPath.Clean(path));
    }

    [Fact]
    public void Path_is_brought_to_normal_form_NFC()
    {
        Assert.Equal("\u00e9.tex", ItemPath.Clean("e\u0301.tex"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/a.tex")]
    [InlineData("a/")]
    [InlineData("a//b.tex")]
    public void Empty_path_or_part_is_refused(string path) => Refused(path, Empty);

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/./b")]
    public void Dot_and_dot_dot_are_refused(string path) => Refused(path, Dots);

    [Theory]
    [InlineData("a\u0001b")]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    [InlineData("a\u0000b")]
    public void Control_character_is_refused(string path) => Refused(path, Control);

    [Theory]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a:b")]
    [InlineData("a\"b")]
    [InlineData("a\\b")]
    [InlineData("a|b")]
    [InlineData("a?b")]
    [InlineData("a*b")]
    [InlineData("C:\\x")]
    public void Character_that_Windows_forbids_is_refused(string path) => Refused(path, Forbidden);

    [Theory]
    [InlineData(" a.tex")]
    [InlineData("dir/ a.tex")]
    public void Space_at_the_start_of_a_part_is_refused(string path) => Refused(path, LeadingSpace);

    [Theory]
    [InlineData("a.tex ")]
    [InlineData("a.")]
    [InlineData("dir /a.tex")]
    [InlineData("dir./a.tex")]
    public void Space_or_dot_at_the_end_of_a_part_is_refused(string path) => Refused(path, TrailingSpaceOrDot);

    [Theory]
    [InlineData("con")]
    [InlineData("con.tex")]
    [InlineData("PRN")]
    [InlineData("Aux.tar.gz")]
    [InlineData("nul/a.tex")]
    [InlineData("a/COM1")]
    [InlineData("com9.txt")]
    [InlineData("lpt1")]
    [InlineData("LPT9.log")]
    public void Windows_device_name_is_refused(string path) => Refused(path, Reserved);

    [Fact]
    public void Lone_surrogate_in_a_name_is_refused()
    {
        Refused("a\uD800.tex", "A name cannot contain broken characters.");
    }

    [Fact]
    public void Part_of_100_characters_is_allowed_and_101_is_refused()
    {
        var longest = new string('a', 100);

        Assert.Equal(longest, ItemPath.Clean(longest));
        Refused(longest + "a", "A name can have at most 100 characters.");
    }

    [Fact]
    public void Path_of_200_characters_is_allowed_and_201_is_refused()
    {
        var first = new string('a', 100);
        var longest = first + "/" + new string('b', 99);

        Assert.Equal(longest, ItemPath.Clean(longest));
        Refused(longest + "b", "A path can have at most 200 characters.");
    }

    [Fact]
    public void Path_of_10_parts_is_allowed_and_11_is_refused()
    {
        var deepest = string.Join('/', Enumerable.Repeat("a", 10));

        Assert.Equal(deepest, ItemPath.Clean(deepest));
        Refused(deepest + "/a", "A path can have at most 10 parts.");
    }

    [Fact]
    public void Key_ignores_upper_and_lower_case()
    {
        Assert.Equal("DIR/MAIN.TEX", ItemPath.Key("Dir/main.tex"));
    }
}
