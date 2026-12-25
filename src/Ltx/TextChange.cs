using System.Text;
using System.Text.Json;

namespace Ltx;

/// <summary>A replacement of one range of a text, in UTF-16 units.</summary>
public sealed record TextEdit(int Start, int Length, string Insert);

/// <summary>
/// ChangeSets in the JSON of CodeMirror: an array over the old text. A number keeps that many
/// characters, [n] deletes n, and [n,"a","b"] replaces n with the lines "a" and "b".
/// </summary>
public static class TextChange
{
    public static string Apply(string text, string changes)
    {
        try
        {
            using var document = JsonDocument.Parse(changes);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw Refused();
            }

            var result = new StringBuilder(text.Length);
            var position = 0;
            foreach (var part in document.RootElement.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Number)
                {
                    var keep = Count(part, text, position);
                    Append(result, text.AsSpan(position, keep));
                    position += keep;
                    continue;
                }

                if (part.ValueKind != JsonValueKind.Array || part.GetArrayLength() == 0)
                {
                    throw Refused();
                }

                // Walked once: to get an element by its index walks over all before it.
                var index = 0;
                foreach (var element in part.EnumerateArray())
                {
                    if (index++ == 0)
                    {
                        var removed = Count(element, text, position);
                        if (SplitsPair(text, position) || SplitsPair(text, position + removed))
                        {
                            throw Refused();
                        }

                        position += removed;
                        continue;
                    }

                    var line = element.ValueKind == JsonValueKind.String ? element.GetString()! : throw Refused();
                    if (line.AsSpan().IndexOfAny('\n', '\r', '\0') >= 0)
                    {
                        throw Refused();
                    }

                    if (index > 2)
                    {
                        Append(result, "\n");
                    }

                    Append(result, line);
                }
            }

            var changed = position == text.Length ? result.ToString() : throw Refused();
            return ItemPath.IsWellFormed(changed) ? changed : throw Refused();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            // GetString throws for an escaped half of a surrogate pair.
            throw new FormatException("This is not a ChangeSet.", error);
        }
    }

    public static string FromEdit(string text, TextEdit edit)
    {
        var (start, length, insert) = edit;
        if (start < 0 || length < 0 || start > text.Length || length > text.Length - start
            || !ItemPath.IsWellFormed(insert)) // the serializer would silently replace a lone surrogate
        {
            throw Refused();
        }

        var parts = new List<object>();
        if (start > 0)
        {
            parts.Add(start);
        }

        if (length > 0 || insert.Length > 0)
        {
            parts.Add(insert.Length == 0 ? [length] : (object[])[length, .. insert.Split('\n')]);
        }

        var rest = text.Length - start - length;
        if (rest > 0)
        {
            parts.Add(rest);
        }

        return JsonSerializer.Serialize(parts);
    }

    /// <summary>A whole number of characters that are still there.</summary>
    private static int Count(JsonElement part, string text, int position) =>
        part.ValueKind == JsonValueKind.Number && part.TryGetInt32(out var count)
        && count >= 0 && count <= text.Length - position
            ? count
            : throw Refused();

    private static void Append(StringBuilder result, ReadOnlySpan<char> piece)
    {
        if (piece.Length > ProjectStore.LongestText - result.Length)
        {
            throw Refused();
        }

        result.Append(piece);
    }

    private static bool SplitsPair(string text, int at) =>
        at > 0 && at < text.Length && char.IsHighSurrogate(text[at - 1]) && char.IsLowSurrogate(text[at]);

    private static FormatException Refused() => new("This is not a ChangeSet for this text.");
}
