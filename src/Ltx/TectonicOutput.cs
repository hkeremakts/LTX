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

    // Lines of Tectonic itself that say nothing about the document.
    private static readonly HashSet<string> Dropped = new(StringComparer.Ordinal)
    {
        "halted on potentially-recoverable error as specified",
        "something bad happened inside XeTeX; its output follows:",
        "the XeTeX engine had an unrecoverable error",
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

            message = message.TrimStart('!', ' '); // TeX begins some messages with "! "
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

    // A drive, a share or a root folder. Folder names may have spaces, the last part ends at one.
    // A share is \\server\share; a lone "\\" is the line break of LaTeX.
    [GeneratedRegex(
        """(?:(?<![A-Za-z])[A-Za-z]:[\\/]|(?<!\\)\\\\(?=[\w.\-?$]+\\[^\\\s'"`])|(?<![\w.\-/\\])/(?=[^\s'"`/]+/))(?>[^\\/:*?"<>|'`\r\n]*[\\/])*[^\s'"`\\/]*""")]
    private static partial Regex AbsolutePath();
}
