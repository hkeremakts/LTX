using System.Globalization;
using System.Text;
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
    private const int MostLetters = 20;

    /// <summary>How the entry about missing letters begins.</summary>
    internal const string MissingLetters = "These letters are missing in the PDF: ";

    /// <summary>How that entry ends if nothing better is known.</summary>
    internal const string ChooseFont = " Choose a font that has them.";

    // Lines of Tectonic itself that say nothing about the document.
    private static readonly HashSet<string> Dropped = new(StringComparer.Ordinal)
    {
        "halted on potentially-recoverable error as specified",
        "something bad happened inside XeTeX; its output follows:",
        "the XeTeX engine had an unrecoverable error",
    };

    // Warnings that begin like this only sum up others, or need nothing from the author.
    private static readonly string[] GeneralWarnings =
    [
        "warnings were issued by the TeX engine",
        "errors were issued by the TeX engine",
        "TeX rerun seems needed",
    ];

    // The advice that follows a letter that cannot be represented.
    private static readonly string[] FontHints =
    [
        "you may need to load the `fontspec` package",
        "choose a different font that covers",
    ];

    public static IReadOnlyList<Problem> Parse(string output, string? log)
    {
        var errors = new List<Problem>();
        var warnings = new List<Problem>();
        var named = new SortedSet<Rune>(); // letters of "could not represent character"
        var coded = new SortedSet<Rune>(); // letters of "Missing character"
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

            if (level == "warning")
            {
                if (message.Length == 0 || BeginsWithOne(message, GeneralWarnings) || BeginsWithOne(message, FontHints)
                    || Collect(NotRepresented(), message, named) || Collect(MissingCharacter(), message, coded))
                {
                    continue;
                }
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

        var letters = named.Count > 0 ? named : coded;
        Problem[] missing = letters.Count > 0 ? [Missing(letters)] : [];
        return [.. errors.Distinct(), .. missing, .. warnings];
    }

    private static bool BeginsWithOne(string message, string[] beginnings) =>
        beginnings.Any(one => message.StartsWith(one, StringComparison.Ordinal));

    /// <summary>True if the line names a letter by its code; the letter is then noted.</summary>
    private static bool Collect(Regex line, string message, SortedSet<Rune> letters)
    {
        var match = line.Match(message);
        if (!match.Success
            || !int.TryParse(
                match.Groups["code"].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
            || !Rune.IsValid(code))
        {
            return false;
        }

        letters.Add(new Rune(code));
        return true;
    }

    private static Problem Missing(SortedSet<Rune> letters)
    {
        var list = string.Join(' ', letters.Take(MostLetters));
        var more = letters.Count > MostLetters ? " …" : "";
        return new Problem("error", null, null, $"{MissingLetters}{list}{more}.{ChooseFont}");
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

    [GeneratedRegex("""^could not represent character ".+?" \(0x(?<code>[0-9A-Fa-f]+)\)""")]
    private static partial Regex NotRepresented();

    [GeneratedRegex("""^Missing character: .*\("(?<code>[0-9A-Fa-f]+)\)""")]
    private static partial Regex MissingCharacter();

    // A drive, a share or a root folder. Folder names may have spaces, the last part ends at one.
    // A share is \\server\share; a lone "\\" is the line break of LaTeX.
    [GeneratedRegex(
        """(?:(?<![A-Za-z])[A-Za-z]:[\\/]|(?<!\\)\\\\(?=[\w.\-?$]+\\[^\\\s'"`])|(?<![\w.\-/\\])/(?=[^\s'"`/]+/))(?>[^\\/:*?"<>|'`\r\n]*[\\/])*[^\s'"`\\/]*""")]
    private static partial Regex AbsolutePath();
}
