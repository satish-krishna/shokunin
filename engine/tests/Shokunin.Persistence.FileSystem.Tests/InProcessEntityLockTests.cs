using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.Persistence.FileSystem.Tests;

public sealed class InProcessEntityLockTests
{
    [Fact]
    public async Task Serializes_access_to_the_same_key_and_times_out_when_held()
    {
        var entityLock = new InProcessEntityLock();

        await using var first = await entityLock.Acquire("entity-1", TimeSpan.FromSeconds(1), CancellationToken.None);

        var secondAttempt = () => entityLock.Acquire("entity-1", TimeSpan.FromMilliseconds(50), CancellationToken.None);
        await secondAttempt.Should().ThrowAsync<TimeoutException>();

        // Independent key is not blocked by entity-1.
        await using var other = await entityLock.Acquire("entity-2", TimeSpan.FromSeconds(1), CancellationToken.None);
        other.Should().NotBeNull();
    }

    [Fact]
    public async Task Double_dispose_releases_semaphore_only_once()
    {
        var entityLock = new InProcessEntityLock();

        var first = await entityLock.Acquire("entity-1", TimeSpan.FromSeconds(1), CancellationToken.None);
        await first.DisposeAsync();
        await first.DisposeAsync(); // idempotent

        // Re-acquiring succeeds and still blocks a concurrent waiter (semaphore count stayed at 1, not 2).
        await using var second = await entityLock.Acquire("entity-1", TimeSpan.FromSeconds(1), CancellationToken.None);
        var third = () => entityLock.Acquire("entity-1", TimeSpan.FromMilliseconds(50), CancellationToken.None);
        await third.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task Rejects_blank_lock_key()
    {
        var entityLock = new InProcessEntityLock();

        var act = () => entityLock.Acquire("  ", TimeSpan.FromSeconds(1), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
