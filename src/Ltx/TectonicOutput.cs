using System.Globalization;
using System.Text.RegularExpressions;

namespace Ltx;

/// <summary>One entry of the list of errors. Level is "error" or "warning".</summary>
public sealed record Problem(string Level, string? File, int? Line, string Message);

/// <summary>Makes a short list from the output and the log of Tectonic.</summary>
public static partial class TectonicOutput
{
    private const int MostOfALevel = 20;
    private const int LongestMessage = 300;
    private const int LongestLogText = 80;
    private const int LongestQuote = 100;

    public const string Hidden =
        "LaTeX stopped here. Its message is not shown, because it could contain text from outside the project.";

    // Lines of Tectonic itself that say nothing about the document.
    private static readonly HashSet<string> Dropped = new(StringComparer.Ordinal)
    {
        "halted on potentially-recoverable error as specified",
        "something bad happened inside XeTeX; its output follows:",
        "the XeTeX engine had an unrecoverable error",
    };

    // The messages without a part of the document that may be shown after a run without deps.mk.
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "Undefined control sequence",
        "Missing $ inserted",
        "Missing } inserted",
        "Missing { inserted",
        "Missing number, treated as zero",
        @"Missing \endcsname inserted",
        @"Missing \endgroup inserted",
        @"Missing \right. inserted",
        "Missing delimiter (. inserted)",
        "Illegal unit of measure (pt inserted)",
        @"Extra alignment tab has been changed to \cr",
        "Extra }, or forgotten $",
        @"Extra }, or forgotten \endgroup",
        "Too many }'s",
        "Misplaced alignment tab character &",
        @"Misplaced \noalign",
        @"Misplaced \omit",
        "Double subscript",
        "Double superscript",
        "Runaway argument",
        "Display math should end with $$",
        "Emergency stop",
        @"LaTeX Error: Missing \begin{document}",
        "LaTeX Error: There's no line here to end",
        @"LaTeX Error: Something's wrong--perhaps a missing \item",
        "LaTeX Error: Not in outer par mode",
        "LaTeX Error: Too many unprocessed floats",
        "LaTeX Error: Can be used only in preamble",
        @"LaTeX Error: \caption outside float",
    };

    public static IReadOnlyList<Problem> Parse(string output, string? log)
    {
        var errors = new List<Problem>();
        var warnings = new List<Problem>();
        foreach (var raw in output.Split('\n'))
        {
            var match = Reported().Match(raw.TrimEnd('\r'));
            if (!match.Success)
            {
                continue;
            }

            var level = match.Groups["level"].Value;
            var message = match.Groups["text"].Value;
            string? file = null;
            int? line = null;
            var place = Place().Match(message);
            if (place.Success && int.TryParse(
                place.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                file = FileName(place.Groups["file"].Value);
                line = number;
                message = place.Groups["text"].Value;
            }

            if (Dropped.Contains(message))
            {
                continue;
            }

            var problem = new Problem(level, file, line, Cut(WithoutServerPaths(message), LongestMessage));
            var list = level == "error" ? errors : warnings;
            if (list.Count < MostOfALevel && !list.Contains(problem))
            {
                list.Add(problem);
            }
        }

        if (log is not null && errors.Count > 0 && errors[0].Line is int first)
        {
            var text = LogText(log, first);
            if (text.Length > 0)
            {
                errors[0] = errors[0] with { Message = Cut($"{errors[0].Message}: {text}", LongestMessage) };
            }
        }

        return [.. errors.Distinct(), .. warnings];
    }

    /// <summary>
    /// For a failed run without deps.mk, so that nothing is known about the files that were read: at most
    /// the first error, made of fixed words and of text that stands in the project.
    /// </summary>
    public static IReadOnlyList<Problem> ParseUnlisted(
        string output, string? log, IReadOnlyDictionary<string, string> texts)
    {
        var first = Parse(output, null).FirstOrDefault(one => one.Level == "error");
        if (first is null)
        {
            return [];
        }

        string? file = null;
        int? line = null;
        string[] lines = [];
        if (first.File is not null && first.Line is int number && texts.TryGetValue(first.File, out var text))
        {
            var all = Lines(text);
            if (number >= 1 && number <= all.Length)
            {
                (file, line, lines) = (first.File, number, all);
            }
        }

        var message = Allowed(first.Message.TrimStart('!', ' ').TrimEnd('.', ' '), lines.Length, texts.Values);

        if (log is not null && line is int found)
        {
            var added = LogText(log, found);
            var quoted = added.StartsWith("...", StringComparison.Ordinal) ? added[3..] : added;
            if (!string.IsNullOrWhiteSpace(quoted) && lines[found - 1].Contains(quoted, StringComparison.Ordinal))
            {
                message = Cut($"{message}: {added}", LongestMessage);
            }
        }

        return [new Problem("error", file, line, message)];
    }

    /// <summary>The message as it may be shown. lineCount is 0 if the file of the error is not known.</summary>
    private static string Allowed(string message, int lineCount, IEnumerable<string> texts)
    {
        if (Known.Contains(message))
        {
            return message;
        }

        var match = KnownWithQuote().Match(message);
        if (!match.Success)
        {
            return Hidden;
        }

        bool Stands(string part) => texts.Any(text => text.Contains(part, StringComparison.Ordinal));

        if (match.Groups["x"].Captures.Any(x => x.Length > LongestQuote || !Stands(x.Value)))
        {
            return Hidden;
        }

        var name = match.Groups["name"];
        if (name.Success
            && (name.Length > LongestQuote || !(Stands(name.Value) || StandsWithoutExtension(name.Value, Stands))))
        {
            return Hidden;
        }

        var n = match.Groups["n"];
        if (n.Success && !(int.TryParse(n.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number >= 1 && number <= lineCount))
        {
            return Hidden;
        }

        // TeX opens a quote with `, it is shown as '.
        var quote = match.Groups["quote"];
        return quote.Success ? $"{message[..quote.Index]}'{message[(quote.Index + 1)..]}" : message;
    }

    private static bool StandsWithoutExtension(string name, Func<string, bool> stands)
    {
        var extension = Path.GetExtension(name);
        return extension is ".tex" or ".sty" or ".cls"
            && name.Length > extension.Length
            && stands(name[..^extension.Length]);
    }

    private static string[] Lines(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        return lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>What the log shows after "l.&lt;line&gt;", otherwise nothing.</summary>
    private static string LogText(string log, int line)
    {
        var start = string.Create(CultureInfo.InvariantCulture, $"l.{line} ");
        var found = log.Split('\n').FirstOrDefault(one => one.StartsWith(start, StringComparison.Ordinal));
        return found is null ? "" : Cut(WithoutServerPaths(found[start.Length..].Trim()), LongestLogText);
    }

    private static string FileName(string file)
    {
        if (file.StartsWith("./", StringComparison.Ordinal))
        {
            file = file[2..];
        }

        var absolute = file.StartsWith('/') || file.StartsWith('\\') || (file.Length > 1 && file[1] == ':');
        return absolute ? LastPart(file) : file;
    }

    private static string WithoutServerPaths(string text) =>
        AbsolutePath().Replace(text, match => LastPart(match.Value));

    private static string LastPart(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        return trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..];
    }

    // Never cuts a surrogate pair in two.
    private static string Cut(string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    [GeneratedRegex("^(?<level>error|warning): (?<text>.*)$")]
    private static partial Regex Reported();

    [GeneratedRegex(@"^(?<file>.+?):(?<line>\d+): (?<text>.*)$")]
    private static partial Regex Place();

    // The known messages with a part of the document: x is its text, name a file, n a line number.
    [GeneratedRegex(
        "^(?:Paragraph ended before (?<x>.+) was complete"
        + "|File ended while scanning use of (?<x>.+)"
        + @"|Argument of (?<x>.+) has an extra \}"
        + "|Use of (?<x>.+) doesn't match its definition"
        + "|You can't use (?<quote>[`'])(?<x>.+)' in "
        + "(?:horizontal|vertical|math|internal vertical|restricted horizontal|display math) mode"
        + "|LaTeX Error: File (?<quote>[`'])(?<name>.+)' not found"
        + "|LaTeX Error: Environment (?<x>.+) undefined"
        + "|LaTeX Error: Command (?<x>.+) (?:already defined|undefined)"
        + @"|LaTeX Error: \\begin\{(?<x>.+)\} on input line (?<n>[0-9]+) ended by \\end\{(?<x>.+)\})$")]
    private static partial Regex KnownWithQuote();

    // A drive, a share or a root folder. Folder names may have spaces, the last part ends at one.
    // A share is \\server\share; a lone "\\" is the line break of LaTeX.
    [GeneratedRegex(
        """(?:(?<![A-Za-z])[A-Za-z]:[\\/]|(?<!\\)\\\\(?=[\w.\-?$]+\\[^\\\s'"`])|(?<![\w.\-/\\])/(?=[^\s'"`/]+/))(?>[^\\/:*?"<>|'`\r\n]*[\\/])*[^\s'"`\\/]*""")]
    private static partial Regex AbsolutePath();
}
