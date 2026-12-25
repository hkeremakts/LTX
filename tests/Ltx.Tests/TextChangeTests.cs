using System.Text.Json;

namespace Ltx.Tests;

/// <summary>ChangeSets as CodeMirror writes them.</summary>
internal static class Change
{
    public static string Insert(int at, string text, int length) =>
        Make(at, [0, .. text.Split('\n')], length - at);

    public static string Delete(int at, int count, int length) => Make(at, [count], length - at - count);

    private static string Make(int before, object[] change, int after)
    {
        var parts = new List<object>();
        if (before > 0)
        {
            parts.Add(before);
        }

        parts.Add(change);
        if (after > 0)
        {
            parts.Add(after);
        }

        return JsonSerializer.Serialize(parts);
    }
}

public sealed class TextChangeTests
{
    [Theory]
    [InlineData("abcdefghi", """[3,[2,"x"],4]""", "abcxfghi")]
    [InlineData("abc", "[3]", "abc")]
    [InlineData("abc", "[1,[1],1]", "ac")]
    [InlineData("abc", """[[0,"x"],3]""", "xabc")]
    [InlineData("abc", """[3,[0,"x"]]""", "abcx")]
    [InlineData("abc", """[1,[0,"x","y"],2]""", "ax\nybc")]
    [InlineData("abc", """[[0,"",""],3]""", "\nabc")]
    [InlineData("abc", """[[3,""]]""", "")]
    [InlineData("a\nb", "[1,[1],1]", "ab")]
    [InlineData("abc", """[0,[1,"A"],1,[1,"C"],0]""", "AbC")]
    [InlineData("", "[]", "")]
    [InlineData("", """[[0,"x"]]""", "x")]
    public void Apply_changes_the_text(string text, string changes, string expected) =>
        Assert.Equal(expected, TextChange.Apply(text, changes));

    [Fact]
    public void Lengths_are_UTF16_units()
    {
        // The emoji counts as 2, the letter with a combining mark as 2.
        Assert.Equal("😀xe\u0301", TextChange.Apply("😀e\u0301", """[2,[0,"x"],2]"""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("3")]
    [InlineData("null")]
    [InlineData("""["abc"]""")]
    [InlineData("[null,3]")]
    [InlineData("[[],3]")]
    [InlineData("""[["a"],3]""")]
    [InlineData("[-1,4]")]
    [InlineData("[[-1],4]")]
    [InlineData("[1.5,1.5]")]
    [InlineData("[[1.5],1.5]")]
    [InlineData("[99999999999999999999]")]
    [InlineData("[[3,1]]")]
    [InlineData("[3,[0,null]]")]
    public void Apply_refuses_what_is_not_a_ChangeSet(string changes) =>
        Assert.Throws<FormatException>(() => TextChange.Apply("abc", changes));

    [Theory]
    [InlineData("[2]")]
    [InlineData("[4]")]
    [InlineData("[[4]]")]
    [InlineData("[3,1]")]
    [InlineData("[]")]
    [InlineData("[2147483647,2147483647,5]")]
    public void Apply_refuses_lengths_that_do_not_add_up_to_the_text(string changes) =>
        Assert.Throws<FormatException>(() => TextChange.Apply("abc", changes));

    [Theory]
    [InlineData("""[3,[0,"a\nb"]]""")]
    [InlineData("""[3,[0,"a\rb"]]""")]
    [InlineData("""[3,[0,"a\u0000b"]]""")]
    [InlineData("""[3,[0,"\ud800"]]""")]
    public void Apply_refuses_line_breaks_NUL_and_lone_surrogates_in_a_line(string changes) =>
        Assert.Throws<FormatException>(() => TextChange.Apply("abc", changes));

    [Theory]
    [InlineData("""[2,[0,"x"],2]""")]
    [InlineData("[1,[1],2]")]
    [InlineData("[2,[1],1]")]
    public void Apply_refuses_to_split_a_surrogate_pair(string changes) =>
        Assert.Throws<FormatException>(() => TextChange.Apply("a😀b", changes));

    [Fact]
    public void Result_can_have_2_000_000_characters_and_not_one_more()
    {
        var text = new string('a', 1_999_999);

        var full = TextChange.Apply(text, """[1999999,[0,"b"]]""");

        Assert.Equal(2_000_000, full.Length);
        Assert.Throws<FormatException>(() => TextChange.Apply(full, """[2000000,[0,"b"]]"""));
    }

    [Fact]
    public async Task A_long_part_with_a_nested_array_is_refused_quickly()
    {
        var changes = "[[0," + string.Concat(Enumerable.Repeat("\"a\",", 200_000)) + "[]]]";

        var apply = Task.Run(() => TextChange.Apply("", changes));
        var first = await Task.WhenAny(apply, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.True(first == apply, "Reading a part took more than 10 seconds: go through it only once.");
        await Assert.ThrowsAsync<FormatException>(() => apply);
    }

    [Theory]
    [InlineData("abcdefghi", 3, 2, "x", "abcxfghi")]
    [InlineData("abc", 0, 0, "x", "xabc")]
    [InlineData("abc", 3, 0, "x\ny\n", "abcx\ny\n")]
    [InlineData("abc", 0, 3, "", "")]
    [InlineData("abc", 1, 1, "", "ac")]
    [InlineData("", 0, 0, "x", "x")]
    [InlineData("", 0, 0, "", "")]
    [InlineData("a😀b", 1, 2, "ğ", "ağb")]
    public void FromEdit_makes_a_ChangeSet_that_does_the_edit(
        string text, int start, int length, string insert, string expected)
    {
        var changes = TextChange.FromEdit(text, new TextEdit(start, length, insert));

        Assert.Equal(expected, TextChange.Apply(text, changes));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    [InlineData(4, 0)]
    [InlineData(2, 2)]
    public void FromEdit_refuses_a_range_outside_the_text(int start, int length) =>
        Assert.Throws<FormatException>(() => TextChange.FromEdit("abc", new TextEdit(start, length, "x")));
}
