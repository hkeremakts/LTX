namespace Ltx;

public sealed class PassageException(string message) : Exception(message);

/// <summary>Finds the one passage of a text that an edit changes.</summary>
public static class Passage
{
    private const int MostLines = 10;

    /// <summary>The edit of the only place of oldText, or a PassageException that says what to do.</summary>
    public static TextEdit Find(string text, string oldText, string newText, string file = "the file")
    {
        var passage = oldText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var replacement = newText.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (replacement.AsSpan().IndexOfAny('\r', '\0') >= 0)
        {
            throw new PassageException("new_text contains a character that is not allowed.");
        }

        if (passage.Length == 0 && text.Length > 0)
        {
            throw new PassageException("old_text is empty.");
        }

        if (passage == replacement)
        {
            throw new PassageException("old_text and new_text are the same.");
        }

        if (passage.Length == 0)
        {
            return new TextEdit(0, 0, replacement);
        }

        var places = new List<int>();
        for (var at = text.IndexOf(passage, StringComparison.Ordinal);
            at >= 0;
            at = text.IndexOf(passage, at + 1, StringComparison.Ordinal)) // overlapping places count too
        {
            places.Add(at);
        }

        return places.Count switch
        {
            1 => new TextEdit(places[0], passage.Length, replacement),
            0 => throw new PassageException(
                $"The passage was not found in {file}. Someone may have changed it. Read the file again."),
            _ => throw new PassageException(
                $"The passage occurs {places.Count} times in {file} (lines {Lines(text, places)}). "
                + "Include more of the text around it."),
        };
    }

    /// <summary>The line of each place; the places are in ascending order.</summary>
    private static string Lines(string text, List<int> places)
    {
        var lines = new List<int>();
        var line = 1;
        var counted = 0;
        foreach (var place in places.Take(MostLines))
        {
            line += text.AsSpan(counted, place - counted).Count('\n');
            counted = place;
            lines.Add(line);
        }

        return string.Join(", ", lines) + (places.Count > MostLines ? ", …" : "");
    }
}
