using System.Security.Cryptography;

namespace Ltx;

public sealed record ClaudeKey(string Id, string Name, long CreatedAt, long? UsedAt);

/// <summary>The personal access keys of Claude. The database holds only their hashes.</summary>
public sealed class ClaudeKeys(Db db, TimeProvider clock)
{
    private const int LongestName = 40;

    private static readonly TimeSpan UseStep = TimeSpan.FromHours(1);

    /// <summary>The key is returned only here.</summary>
    public (ClaudeKey Info, string Key) Create(string name)
    {
        var clean = name.Trim();
        if (clean.EnumerateRunes().Count() is 0 or > LongestName || clean.Any(char.IsControl)
            || !ItemPath.IsWellFormed(clean))
        {
            throw new StoreException("bad_request", "The request could not be read.");
        }

        var key = "ltx_" + Auth.NewToken();
        var info = new ClaudeKey(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), clean, Now(), null);
        using var connection = db.Open();
        connection.Command(
            "INSERT INTO claude_keys(id, hash, name, created_at) VALUES($id, $hash, $name, $now)",
            ("$id", info.Id), ("$hash", Auth.HashToken(key)), ("$name", info.Name), ("$now", info.CreatedAt)).Run();
        return (info, key);
    }

    public IReadOnlyList<ClaudeKey> List()
    {
        using var connection = db.Open();
        using var command = connection.Command(
            "SELECT id, name, created_at, used_at FROM claude_keys ORDER BY created_at, id");
        using var row = command.ExecuteReader();
        var keys = new List<ClaudeKey>();
        while (row.Read())
        {
            keys.Add(new ClaudeKey(
                row.GetString(0), row.GetString(1), row.GetInt64(2), row.IsDBNull(3) ? null : row.GetInt64(3)));
        }

        return keys;
    }

    public void Revoke(string id)
    {
        using var connection = db.Open();
        connection.Command("DELETE FROM claude_keys WHERE id = $id", ("$id", id)).Run();
    }

    /// <summary>The name of a living key, or null. Notes the use, at most once an hour.</summary>
    public string? NameFor(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        var hash = Auth.HashToken(key);
        using var connection = db.Open();
        string name;
        long? used;
        using (var command = connection.Command(
            "SELECT name, used_at FROM claude_keys WHERE hash = $hash", ("$hash", hash)))
        {
            using var row = command.ExecuteReader();
            if (!row.Read())
            {
                return null;
            }

            name = row.GetString(0);
            used = row.IsDBNull(1) ? null : row.GetInt64(1);
        }

        var now = Now();
        if (used is null || now - used >= (long)UseStep.TotalMilliseconds)
        {
            connection.Command(
                "UPDATE claude_keys SET used_at = $now WHERE hash = $hash", ("$now", now), ("$hash", hash)).Run();
        }

        return name;
    }

    private long Now() => clock.GetUtcNow().ToUnixTimeMilliseconds();
}
