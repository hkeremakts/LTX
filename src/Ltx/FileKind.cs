using System.Text;
using System.Text.Unicode;

namespace Ltx;

/// <summary>Which files are text, and which are shown in the browser.</summary>
public static class FileKind
{
    private static readonly HashSet<string> TextEndings = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tex", ".bib", ".sty", ".cls", ".bst", ".bbx", ".cbx", ".lbx", ".def",
        ".cfg", ".clo", ".ltx", ".tikz", ".md", ".txt", ".csv", ".dat",
    };

    // The endings of files that a LaTeX user expects to edit.
    private static readonly HashSet<string> EditedEndings = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tex", ".bib", ".sty", ".cls",
    };

    /// <summary>True for a text file, with its text without BOM and with "\n" as the only line ending.</summary>
    public static bool TryText(string path, byte[] data, out string text)
    {
        text = "";
        if (!TextEndings.Contains(Path.GetExtension(path)) || !Utf8.IsValid(data))
        {
            return false;
        }

        ReadOnlySpan<byte> bytes = data;
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
        {
            bytes = bytes[Encoding.UTF8.Preamble.Length..];
        }

        var lines = ProjectStore.NormalizeLines(Encoding.UTF8.GetString(bytes));
        if (lines.Length > ProjectStore.LongestText || lines.Contains('\0'))
        {
            return false;
        }

        text = lines;
        return true;
    }

    /// <summary>The type of an image that the browser may show, otherwise null.</summary>
    public static string? PreviewType(string path) => Path.GetExtension(path).ToUpperInvariant() switch
    {
        ".PNG" => "image/png",
        ".JPG" or ".JPEG" => "image/jpeg",
        ".GIF" => "image/gif",
        ".WEBP" => "image/webp",
        _ => null,
    };

    /// <summary>True for a LaTeX file that cannot be edited because of its encoding.</summary>
    internal static bool NotUtf8(string path, byte[] data) =>
        EditedEndings.Contains(Path.GetExtension(path)) && !Utf8.IsValid(data);
}
