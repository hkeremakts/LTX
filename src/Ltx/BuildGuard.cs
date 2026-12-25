using System.Text.RegularExpressions;

namespace Ltx;

/// <summary>No document may read files outside its project.</summary>
public static partial class BuildGuard
{
    public const string Outside = "The document reads a file outside the project.";

    // Longer arguments are not looked at here; the list of read files still is, after the build.
    private const int LongestArgument = 4096;

    /// <summary>Looks for file commands with a path that leaves the project, before the build.</summary>
    public static IReadOnlyList<Problem> CheckSource(string file, string text)
    {
        var source = string.Join('\n', text.Split('\n').Select(WithoutComment));
        var problems = new List<Problem>();
        var line = 1;
        var counted = 0;
        foreach (Match match in FileCommand().Matches(source))
        {
            var command = match.Groups["command"];
            if (!Arguments(source, command.Index + command.Length, command.Value).Any(LeavesProject))
            {
                continue;
            }

            line += source.AsSpan(counted, command.Index - counted).Count('\n');
            counted = command.Index;
            var problem = new Problem("error", file, line, Outside);
            if (problems.Count == 0 || problems[^1] != problem)
            {
                problems.Add(problem);
            }
        }

        return problems;
    }

    /// <summary>True if the list of the files that were really read names one outside the build folder.</summary>
    public static bool ReadsOutside(string makefileRules, string buildFolder)
    {
        var folder = buildFolder.TrimEnd('/', '\\');
        var windows = folder.Length > 1 && folder[1] == ':';
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rules = makefileRules;
        foreach (var written in new[] { folder, folder.Replace('\\', '/'), folder.Replace('/', '\\') })
        {
            rules = rules
                .Replace(written + "/", "", comparison)
                .Replace(written + "\\", "", comparison);
        }

        return rules.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(name => name != "\\") // a line continuation
            .Any(name => name.StartsWith('/') || name.StartsWith('\\') || HasDrive(name.TrimEnd(':'))
                || HasParent(name)); // the colon after a target does not make it a drive
    }

    private static bool HasDrive(string path) => path.Length > 1 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    private static bool HasParent(string path) => path.Split('/', '\\').Contains("..");

    private static bool LeavesProject(string argument)
    {
        var path = argument.Trim().Trim('"').Trim();
        return path.StartsWith('/') || path.StartsWith('~') || path.StartsWith(@"\\", StringComparison.Ordinal)
            || HasDrive(path) || HasParent(path);
    }

    // A % starts a comment unless an odd number of backslashes stands before it.
    private static string WithoutComment(string line)
    {
        var backslashes = 0;
        for (var at = 0; at < line.Length; at++)
        {
            if (line[at] == '%' && backslashes % 2 == 0)
            {
                return line[..at];
            }

            backslashes = line[at] == '\\' ? backslashes + 1 : 0;
        }

        return line;
    }

    private static IEnumerable<string> Arguments(string text, int at, string command)
    {
        if (at < text.Length && text[at] == '*')
        {
            at++;
        }

        at = SkipSpace(text, at);
        if (command == "openin")
        {
            var reader = Reader().Match(text, at);
            if (reader.Success)
            {
                at += reader.Length;
            }
        }

        while (at < text.Length && text[at] == '[')
        {
            var end = text.IndexOf(']', at, Math.Min(LongestArgument, text.Length - at));
            if (end < 0)
            {
                yield break;
            }

            at = SkipSpace(text, end + 1);
        }

        if (command == "import")
        {
            for (var number = 0; number < 2; number++)
            {
                yield return Argument(text, ref at);
                at = SkipSpace(text, at);
            }

            yield break;
        }

        var argument = Argument(text, ref at);
        if (command is "usepackage" or "RequirePackage" or "bibliography")
        {
            foreach (var one in argument.Split(','))
            {
                yield return one;
            }
        }
        else
        {
            yield return argument;
        }
    }

    private static int SkipSpace(string text, int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at]))
        {
            at++;
        }

        return at;
    }

    /// <summary>What is in the braces, or else the word up to the next space or brace.</summary>
    private static string Argument(string text, ref int at)
    {
        var braces = at < text.Length && text[at] == '{';
        var start = braces ? ++at : at;
        var last = Math.Min(text.Length, start + LongestArgument);
        var depth = 0;
        while (at < last)
        {
            var one = text[at];
            if (braces)
            {
                if (one == '}' && depth == 0)
                {
                    return text[start..at++];
                }

                depth += one == '{' ? 1 : one == '}' ? -1 : 0;
            }
            else if (char.IsWhiteSpace(one) || one is '{' or '}')
            {
                break;
            }

            at++;
        }

        return text[start..at];
    }

    // The backslash of the command must not be the second half of "\\".
    [GeneratedRegex(
        @"(?<!\\)(?:\\\\)*\\(?<command>input|include|subfile|import|openin|includegraphics|lstinputlisting"
        + "|verbatiminput|bibliography|addbibresource|InputIfFileExists|IfFileExists|usepackage|RequirePackage)"
        + "(?![A-Za-z])")]
    private static partial Regex FileCommand();

    [GeneratedRegex(@"\G(?:\\[A-Za-z@]+|\d+)\s*=?\s*")]
    private static partial Regex Reader();
}
