using System;
using System.Threading;
using Microsoft.Extensions.Logging;
using Shokunin.Modules.Definitions.Domain;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Counts the version-race collisions an IDefinitionStore reports, so the shared concurrency fact can
/// assert a collision actually happened instead of hoping one did.
/// </summary>
/// <remarks>
/// Without this, a concurrency fact is satisfied equally well by publishes that merely serialized and
/// never collided — which is exactly the weakness the whole-branch review named. Collisions are
/// recognized by DefinitionStoreLog.VersionRaceLost's event id rather than by message text, so the
/// proof does not break the day someone rewords the log line.
/// </remarks>
public sealed class DefinitionStoreRaceLog
{
    private int _collisions;

    public int Collisions => Volatile.Read(ref _collisions);

    public void Reset() => Interlocked.Exchange(ref _collisions, 0);

    public ILogger<T> For<T>() => new Sink<T>(this);

    private sealed class Sink<T>(DefinitionStoreRaceLog log) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId == DefinitionStoreLog.VersionRaceLost)
            {
                Interlocked.Increment(ref log._collisions);
            }
        }
    }
}
