namespace Ltx.Tests;

/// <summary>Finding the one passage that an edit of Claude changes.</summary>
public sealed class PassageTests
{
    private const string Same = "old_text and new_text are the same.";

    private static string Change(string text, string oldText, string newText)
    {
        var edit = Passage.Find(text, oldText, newText, "main.tex");
        return text[..edit.Start] + edit.Insert + text[(edit.Start + edit.Length)..];
    }

    private static void Refused(string message, string text, string oldText, string newText) =>
        Assert.Equal(
            message,
            Assert.Throws<PassageException>(() => Passage.Find(text, oldText, newText, "main.tex")).Message);

    [Theory]
    [InlineData("one two three", "two", "2", "one 2 three")]
    [InlineData("one two three", "one ", "", "two three")]
    [InlineData("a\nb\nc\n", "b\n", "x\ny\n", "a\nx\ny\nc\n")]
    [InlineData("ğüş İı", "İ", "i", "ğüş iı")]
    public void The_one_passage_is_replaced(string text, string oldText, string newText, string expected) =>
        Assert.Equal(expected, Change(text, oldText, newText));

    [Fact]
    public void Windows_line_ends_in_both_texts_count_as_newlines() =>
        Assert.Equal("a\nx\ny\nd", Change("a\nb\nc\nd", "b\r\nc", "x\r\ny"));

    [Theory]
    [InlineData("abc", "abd")]
    [InlineData("abc", "ABC")]
    [InlineData("é", "e\u0301")] // compared character by character, not by what it looks like
    [InlineData("", "a")]
    public void A_missing_passage_is_refused(string text, string oldText) => Refused(
        "The passage was not found in main.tex. Someone may have changed it. Read the file again.",
        text, oldText, "new");

    [Fact]
    public void A_passage_that_occurs_several_times_is_refused_with_its_lines() => Refused(
        "The passage occurs 3 times in main.tex (lines 1, 3, 4). Include more of the text around it.",
        "x\na\nx\nx", "x", "y");

    [Theory]
    [InlineData(10, "1, 2, 3, 4, 5, 6, 7, 8, 9, 10")]
    [InlineData(11, "1, 2, 3, 4, 5, 6, 7, 8, 9, 10, …")]
    [InlineData(500, "1, 2, 3, 4, 5, 6, 7, 8, 9, 10, …")]
    public void At_most_10_lines_are_listed(int places, string lines) => Refused(
        $"The passage occurs {places} times in main.tex (lines {lines}). Include more of the text around it.",
        string.Concat(Enumerable.Repeat("x\n", places)), "x", "y");

    [Theory]
    [InlineData("x\ry")]
    [InlineData("\r")]
    [InlineData("x\r\r\n")]
    [InlineData("x\0y")]
    public void A_new_text_with_a_lone_return_or_a_NUL_is_refused(string newText) =>
        Refused("new_text contains a character that is not allowed.", "abc", "b", newText);

    [Fact]
    public void Overlapping_places_count_too() => Refused(
        "The passage occurs 2 times in main.tex (lines 1, 1). Include more of the text around it.",
        "aaa", "aa", "b");

    [Fact]
    public void An_empty_old_text_fills_an_empty_file() => Assert.Equal("hello\n", Change("", "", "hello\n"));

    [Fact]
    public void An_empty_old_text_is_refused_for_a_file_with_text() => Refused("old_text is empty.", "a", "", "b");

    [Theory]
    [InlineData("abc", "b", "b")]
    [InlineData("a\nb", "a\r\nb", "a\nb")]
    public void Equal_texts_are_refused(string text, string oldText, string newText) =>
        Refused(Same, text, oldText, newText);

    [Fact]
    public void Without_a_name_the_message_speaks_of_the_file() => Assert.Equal(
        "The passage was not found in the file. Someone may have changed it. Read the file again.",
        Assert.Throws<PassageException>(() => Passage.Find("a", "b", "c")).Message);
}
