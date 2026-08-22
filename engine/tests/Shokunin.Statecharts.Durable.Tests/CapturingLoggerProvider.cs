using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// A tiny <see cref="ILoggerProvider"/> that captures every log call as a <see cref="LogEntry"/> --
/// level, category, rendered message, and the structured state key/value pairs -- so tests can assert
/// the ACTUAL log output at the silent-drop points (this repo's "assert observable behavior" rule),
/// not an interaction count on a mock. Register via <c>services.AddLogging(b =&gt; b.AddProvider(provider))</c>.
/// </summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<LogEntry> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);

    public void Dispose() { }

    /// <summary>Returns the value logged under <paramref name="key"/> in the first entry that carries it.</summary>
    public object? TagValue(string key) =>
        Entries.SelectMany(e => e.State).Where(kv => kv.Key == key).Select(kv => kv.Value).FirstOrDefault();

    private sealed class CapturingLogger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var kvps = state as IReadOnlyList<KeyValuePair<string, object?>>
                       ?? new List<KeyValuePair<string, object?>>();
            entries.Enqueue(new LogEntry(logLevel, category, formatter(state, exception), kvps));
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}

public sealed record LogEntry(
    LogLevel Level,
    string Category,
    string Message,
    IReadOnlyList<KeyValuePair<string, object?>> State);
