using System.Text;

namespace Ltx;

/// <summary>Which names and paths of projects, folders and files are allowed.</summary>
public static class ItemPath
{
    private const int LongestName = 100;
    private const int LongestPath = 200;
    private const int MostParts = 10;
    private const string Forbidden = "<>:\"\\|?*";
    private const string ForbiddenMessage = "A name cannot contain < > : \" \\ | ? *";

    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>The path in normal form NFC, or a StoreException "bad_name" that names the problem.</summary>
    public static string Clean(string path)
    {
        var clean = Normalize(path);
        var parts = clean.Split('/');
        foreach (var part in parts)
        {
            Check(part);
        }

        if (parts.Length > MostParts)
        {
            throw Bad("A path can have at most 10 parts.");
        }

        return clean.Length > LongestPath ? throw Bad("A path can have at most 200 characters.") : clean;
    }

    /// <summary>For comparing names without regard to upper and lower case.</summary>
    public static string Key(string path) => path.ToUpperInvariant();

    /// <summary>Like Clean, for a name that is a single part, such as the name of a project.</summary>
    internal static string CleanName(string name)
    {
        var clean = Normalize(name);
        if (clean.Contains('/'))
        {
            throw Bad(ForbiddenMessage);
        }

        Check(clean);
        return clean;
    }

    /// <summary>False for a lone surrogate. Text like that cannot be stored as UTF-8.</summary>
    internal static bool IsWellFormed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string Normalize(string text) =>
        // Normalize throws on a lone surrogate and on U+FFFE, so both are checked first.
        IsWellFormed(text) && !text.Contains('\uFFFE')
            ? text.Normalize(NormalizationForm.FormC)
            : throw Bad("A name cannot contain broken characters.");

    private static void Check(string part)
    {
        if (part.Length == 0)
        {
            throw Bad("A name cannot be empty.");
        }

        if (part is "." or "..")
        {
            throw Bad("A name cannot be . or ..");
        }

        if (part.Any(char.IsControl))
        {
            throw Bad("A name cannot contain control characters.");
        }

        if (part.Any(Forbidden.Contains))
        {
            throw Bad(ForbiddenMessage);
        }

        if (part[0] == ' ')
        {
            throw Bad("A name cannot start with a space.");
        }

        if (part[^1] is ' ' or '.')
        {
            throw Bad("A name cannot end with a space or a dot.");
        }

        if (Devices.Contains(part.Split('.')[0]))
        {
            throw Bad("Windows reserves this name.");
        }

        if (part.Length > LongestName)
        {
            throw Bad("A name can have at most 100 characters.");
        }
    }

    private static StoreException Bad(string message) => new("bad_name", message);
}
