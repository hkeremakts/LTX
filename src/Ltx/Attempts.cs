namespace Ltx;

/// <summary>Wrong passwords and codes, kept in the database so that a restart does not reset them.</summary>
public sealed class Attempts(Db db, TimeProvider clock)
{
    private const int FreeAttempts = 3;
    private const int AttemptsPerKey = 20;
    private const int TotalPerHour = 30;
    private const int TotalPerDay = 100;
    private const long Hour = 60 * 60 * 1000;
    private const long Day = 24 * Hour;
    private const long FirstWait = 10 * 1000;

    /// <summary>
    /// Stores an attempt before the password is checked. It counts as wrong until Succeeded removes it.
    /// With WaitSeconds above 0 the attempt is refused and nothing is stored.
    /// </summary>
    public (long Id, int WaitSeconds) Begin(string key, bool countsInTotal)
    {
        using var connection = db.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        connection.Command("DELETE FROM attempts WHERE at <= $old", ("$old", now - Day)).Run();

        var wait = KeyWait(connection, key, now);
        if (countsInTotal)
        {
            wait = Math.Max(wait, TotalWait(connection, now, Hour, TotalPerHour));
            wait = Math.Max(wait, TotalWait(connection, now, Day, TotalPerDay));
        }

        long id = 0;
        if (wait <= 0)
        {
            id = (long)connection.Command(
                "INSERT INTO attempts(key, in_total, at) VALUES ($key, $total, $now) RETURNING id",
                ("$key", key), ("$total", countsInTotal ? 1 : 0), ("$now", now)).Value()!;
        }

        transaction.Commit();
        return (id, wait <= 0 ? 0 : (int)((wait + 999) / 1000));
    }

    /// <summary>Removes the attempts of this key.</summary>
    public void Succeeded(string key)
    {
        using var connection = db.Open();
        connection.Command("DELETE FROM attempts WHERE key = $key", ("$key", key)).Run();
    }

    /// <summary>Milliseconds until this key may try again.</summary>
    private static long KeyWait(Microsoft.Data.Sqlite.SqliteConnection connection, string key, long now)
    {
        using var command = connection.Command(
            "SELECT count(*), min(at), max(at) FROM attempts WHERE key = $key", ("$key", key));
        using var reader = command.ExecuteReader();
        reader.Read();
        var count = reader.GetInt32(0);
        if (count < FreeAttempts)
        {
            return 0;
        }

        if (count >= AttemptsPerKey)
        {
            return reader.GetInt64(1) + Day - now;
        }

        var delay = Math.Min(FirstWait << (count - FreeAttempts), Hour);
        return reader.GetInt64(2) + delay - now;
    }

    /// <summary>Milliseconds until fewer than the limit of all counted attempts lie within the span.</summary>
    private static long TotalWait(Microsoft.Data.Sqlite.SqliteConnection connection, long now, long span, int limit)
    {
        var at = connection.Command(
            "SELECT at FROM attempts WHERE in_total = 1 AND at > $from ORDER BY at DESC LIMIT 1 OFFSET $skip",
            ("$from", now - span), ("$skip", limit - 1)).Value();
        return at is long oldest ? oldest + span - now : 0;
    }
}
