using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Ltx;

/// <summary>What may be shown of an error: never its message, a path or a value.</summary>
public sealed record ErrorNote(long At, string Type, int? Code, string? Method)
{
    public static ErrorNote From(Exception error, long at)
    {
        var code = error switch
        {
            SqliteException sqlite => sqlite.SqliteErrorCode,
            Win32Exception win32 => win32.NativeErrorCode,
            _ => error.HResult,
        };
        return new ErrorNote(at, error.GetType().Name, code, FirstOwnMethod(error));
    }

    private static string? FirstOwnMethod(Exception error)
    {
        foreach (var frame in new StackTrace(error).GetFrames())
        {
            var method = frame.GetMethod();
            var type = method?.DeclaringType;
            if (method is not null && type is not null
                && (type.Namespace == "Ltx" || type.Namespace?.StartsWith("Ltx.", StringComparison.Ordinal) == true))
            {
                return Name(method, type);
            }
        }

        return null;
    }

    // Lambdas and async methods live in generated types and names such as "<Open>b__1".
    private static string Name(MethodBase method, Type type)
    {
        var name = method.Name;
        while (type.Name.StartsWith('<') && type.DeclaringType is not null)
        {
            if (!name.StartsWith('<') && type.Name.IndexOf('>') > 1)
            {
                name = type.Name;
            }

            type = type.DeclaringType;
        }

        var end = name.IndexOf('>');
        if (name.StartsWith('<') && end > 1)
        {
            name = name[1..end];
        }

        return $"{type.FullName}.{name}";
    }
}

/// <summary>Keeps the last errors of the log in memory.</summary>
public sealed class RecentErrors(TimeProvider clock) : ILoggerProvider
{
    private const int Capacity = 20;
    private readonly Queue<ErrorNote> _notes = new();

    /// <summary>The newest error first.</summary>
    public IReadOnlyList<ErrorNote> List()
    {
        lock (_notes)
        {
            return _notes.Reverse().ToArray();
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
        // Nothing to release: the notes are only in memory.
    }

    private void Add(Exception error)
    {
        var note = ErrorNote.From(error, clock.GetUtcNow().ToUnixTimeMilliseconds());
        lock (_notes)
        {
            _notes.Enqueue(note);
            if (_notes.Count > Capacity)
            {
                _notes.Dequeue();
            }
        }
    }

    private sealed class Logger(RecentErrors errors) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Error or LogLevel.Critical;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null && IsEnabled(logLevel))
            {
                errors.Add(exception);
            }
        }
    }
}
