using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Ltx;

/// <summary>Error: "wrong_password", "wrong_code", "bad_password", "wait", "closed", "locked", "unprepared".</summary>
public sealed record LoginResult(string? Token, string? Error = null, int? RetryAfterSeconds = null);

/// <summary>The one team password and the sessions of the browsers.</summary>
public sealed class Auth(Db db, Attempts attempts, IConfiguration config, TimeProvider clock)
{
    public const string CookieName = "ltx_session";

    internal static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(90);

    private const string Scheme = "pbkdf2-sha256";
    private const int Rounds = 600_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int MaxPasswordLength = 1000;

    // Hashing is expensive on purpose, so it must not take over the server.
    private static readonly SemaphoreSlim Hashing = new(2, 2);

    /// <summary>Raised after the password changed.</summary>
    public event Action? AllSignedOut;

    /// <summary>Raised after a session was signed out.</summary>
    public event Action? SignedOut;

    /// <summary>
    /// Held while sessions are ended, and by whoever checks a session and then stores something for it.
    /// It is taken before the lock of a file and before the lock of LiveHub.
    /// </summary>
    internal Lock SessionGate { get; } = new();

    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string HashToken(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>"ready"; without a password "locked", or "unprepared" if LTX_SETUP_HASH is not valid.</summary>
    public string State()
    {
        using var connection = db.Open();
        if (StoredPassword(connection) is not null)
        {
            return "ready";
        }

        return SetupHash() is null ? "unprepared" : "locked";
    }

    public LoginResult SetUp(string code, string password, string ip)
    {
        if (IsSetUp())
        {
            return Refused("closed");
        }

        var expected = SetupHash();
        if (expected is null)
        {
            return Refused("unprepared");
        }

        var key = "setup:" + Address(ip);
        var wait = attempts.Begin(key, countsInTotal: false).WaitSeconds;
        if (wait > 0)
        {
            return new LoginResult(null, "wait", wait);
        }

        var given = SHA256.HashData(Encoding.UTF8.GetBytes(code.Trim()));
        if (!CryptographicOperations.FixedTimeEquals(given, expected))
        {
            return Refused("wrong_code");
        }

        attempts.Succeeded(key);
        var clean = Clean(password);
        if (clean is null)
        {
            return Refused("bad_password");
        }

        var stored = Store(clean);
        using var connection = db.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (HasSetup(connection))
        {
            return Refused("closed");
        }

        connection.Command(
            "INSERT INTO settings(key, value) VALUES ('password', $password), ('setup_done', $now)",
            ("$password", stored), ("$now", Now().ToString(CultureInfo.InvariantCulture))).Run();
        var token = CreateSession(connection);
        transaction.Commit();
        return new LoginResult(token);
    }

    public LoginResult Login(string password, string ip, string? oldToken)
    {
        string? stored;
        var key = "ip:" + Address(ip);
        var countsInTotal = true;
        using (var connection = db.Open())
        {
            stored = StoredPassword(connection);
            if (stored is null)
            {
                return Refused("locked");
            }

            // A browser that a password change signed out has its own limit, so that
            // an attacker cannot lock out the team after a change.
            if (!string.IsNullOrEmpty(oldToken) && WasSignedOut(connection, HashToken(oldToken)))
            {
                key = "browser:" + HashToken(oldToken);
                countsInTotal = false;
            }
        }

        var wait = attempts.Begin(key, countsInTotal).WaitSeconds;
        if (wait > 0)
        {
            return new LoginResult(null, "wait", wait);
        }

        var clean = Clean(password);
        if (clean is null || !Matches(clean, stored))
        {
            return Refused("wrong_password");
        }

        attempts.Succeeded(key);
        using var writer = db.Open();
        using var transaction = writer.BeginTransaction(deferred: false);

        // The password may have changed while this one was checked.
        if (StoredPassword(writer) != stored)
        {
            return Refused("wrong_password");
        }

        var token = CreateSession(writer);
        transaction.Commit();
        return new LoginResult(token);
    }

    public LoginResult ChangePassword(string current, string next, string token)
    {
        if (!SessionIsValid(token))
        {
            return Refused("wrong_password");
        }

        string stored;
        using (var connection = db.Open())
        {
            stored = StoredPassword(connection)!;
        }

        var key = "browser:" + HashToken(token);
        var wait = attempts.Begin(key, countsInTotal: false).WaitSeconds;
        if (wait > 0)
        {
            return new LoginResult(null, "wait", wait);
        }

        var cleanCurrent = Clean(current);
        if (cleanCurrent is null || !Matches(cleanCurrent, stored))
        {
            return Refused("wrong_password");
        }

        attempts.Succeeded(key);
        var cleanNext = Clean(next);
        if (cleanNext is null)
        {
            return Refused("bad_password");
        }

        var replacement = Store(cleanNext);
        string fresh;
        lock (SessionGate)
        {
            using var connection = db.Open();
            using var transaction = connection.BeginTransaction(deferred: false);

            // Another change may have happened while the hashes were computed.
            // A logout removes the session, another password change ends it.
            if (StoredPassword(connection) != stored || !HasSession(connection, HashToken(token)))
            {
                return Refused("wrong_password");
            }

            connection.Command(
                "UPDATE settings SET value = $password WHERE key = 'password'", ("$password", replacement)).Run();
            connection.Command("UPDATE sessions SET ended_at = $now WHERE ended_at IS NULL", ("$now", Now())).Run();
            connection.Command("DELETE FROM claude_keys").Run();
            fresh = CreateSession(connection);
            transaction.Commit();
        }

        AllSignedOut?.Invoke();
        return new LoginResult(fresh);
    }

    public bool SessionIsValid(string? token) => CheckSession(token).Valid;

    /// <summary>Refreshed says that the time of use was written, so the cookie is due again.</summary>
    internal (bool Valid, bool Refreshed) CheckSession(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return (false, false);
        }

        var hash = HashToken(token);
        using var connection = db.Open();
        var now = Now();
        if (LastUse(connection, hash, now) is not long used)
        {
            return (false, false);
        }

        if (now - used < (long)TimeSpan.FromDays(1).TotalMilliseconds)
        {
            return (true, false);
        }

        connection.Command("UPDATE sessions SET used_at = $now WHERE hash = $hash", ("$now", now), ("$hash", hash))
            .Run();
        return (true, true);
    }

    public void Logout(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return;
        }

        lock (SessionGate)
        {
            using var connection = db.Open();
            connection.Command("DELETE FROM sessions WHERE hash = $hash", ("$hash", HashToken(token))).Run();
        }

        SignedOut?.Invoke();
    }

    /// <summary>Like SessionIsValid, but writes nothing, so the cookie stays due for the next request.</summary>
    internal bool SessionIsLive(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        using var connection = db.Open();
        return LastUse(connection, HashToken(token), Now()) is not null;
    }

    /// <summary>True once a setup has happened. Only the database decides this.</summary>
    internal bool IsSetUp()
    {
        using var connection = db.Open();
        return HasSetup(connection);
    }

    private static LoginResult Refused(string error) => new(null, error);

    /// <summary>When the session was last used, or null if it has ended or expired.</summary>
    private static long? LastUse(SqliteConnection connection, string hash, long now)
    {
        var found = connection.Command(
            "SELECT used_at FROM sessions WHERE hash = $hash AND ended_at IS NULL "
            + "AND EXISTS (SELECT 1 FROM settings WHERE key = 'password')",
            ("$hash", hash)).Value();
        return found is long used && now - used <= (long)SessionLifetime.TotalMilliseconds ? used : null;
    }

    private static bool HasSetup(SqliteConnection connection) =>
        connection.Command("SELECT 1 FROM settings WHERE key IN ('password', 'setup_done')").Value() is not null;

    private static string? StoredPassword(SqliteConnection connection) =>
        connection.Command("SELECT value FROM settings WHERE key = 'password'").Value() as string;

    private static bool WasSignedOut(SqliteConnection connection, string hash) =>
        connection.Command("SELECT 1 FROM sessions WHERE hash = $hash AND ended_at IS NOT NULL", ("$hash", hash))
            .Value() is not null;

    private static bool HasSession(SqliteConnection connection, string hash) =>
        connection.Command("SELECT 1 FROM sessions WHERE hash = $hash AND ended_at IS NULL", ("$hash", hash))
            .Value() is not null;

    /// <summary>The password in the form that is hashed, or null if it is not allowed.</summary>
    private static string? Clean(string password)
    {
        string clean;
        try
        {
            clean = password.Normalize(NormalizationForm.FormC).Trim();
        }
        catch (ArgumentException)
        {
            return null; // half of a surrogate pair
        }

        var length = clean.EnumerateRunes().Count();
        return length is 0 or > MaxPasswordLength || clean.Any(char.IsControl) ? null : clean;
    }

    private static string Store(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(password, salt, Rounds, HashBytes);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Scheme}${Rounds}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    private static bool Matches(string password, string stored)
    {
        var parts = stored.Split('$');
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Derive(
            password, Convert.FromBase64String(parts[2]), int.Parse(parts[1], CultureInfo.InvariantCulture),
            expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static byte[] Derive(string password, byte[] salt, int rounds, int length)
    {
        Hashing.Wait();
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password), salt, rounds, HashAlgorithmName.SHA256, length);
        }
        finally
        {
            Hashing.Release();
        }
    }

    /// <summary>One visitor, one name: IPv4 inside IPv6 is unwrapped, other IPv6 is cut to /64.</summary>
    private static string Address(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address))
        {
            return ip;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4().ToString();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    /// <summary>The configured hash of the setup code, or null if it is empty or malformed.</summary>
    private byte[]? SetupHash()
    {
        var text = config["LTX_SETUP_HASH"];
        return text is { Length: 64 } && text.All(char.IsAsciiHexDigit) ? Convert.FromHexString(text) : null;
    }

    private long Now() => clock.GetUtcNow().ToUnixTimeMilliseconds();

    private string CreateSession(SqliteConnection connection)
    {
        var token = NewToken();
        connection.Command(
            "INSERT INTO sessions(hash, created_at, used_at) VALUES ($hash, $now, $now)",
            ("$hash", HashToken(token)), ("$now", Now())).Run();
        return token;
    }
}

/// <summary>Short forms for one statement. A command joins the open transaction of its connection.</summary>
internal static class Sql
{
    public static SqliteCommand Command(
        this SqliteConnection connection, string sql, params (string Name, object Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }

    public static void Run(this SqliteCommand command)
    {
        using (command)
        {
            command.ExecuteNonQuery();
        }
    }

    public static object? Value(this SqliteCommand command)
    {
        using (command)
        {
            return command.ExecuteScalar();
        }
    }
}
