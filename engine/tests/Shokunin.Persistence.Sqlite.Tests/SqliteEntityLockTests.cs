using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.Persistence.Sqlite.Tests;

public sealed class SqliteEntityLockTests
{
    [Fact]
    public async Task Same_key_blocks_concurrent_caller_until_released()
    {
        var entityLock = new SqliteEntityLock();

        await using var first = await entityLock.Acquire("entity-1", TimeSpan.FromSeconds(2), CancellationToken.None);

        var secondTask = entityLock.Acquire("entity-1", TimeSpan.FromSeconds(2), CancellationToken.None);
        await Task.Delay(50);
        secondTask.IsCompleted.Should().BeFalse();

        await first.DisposeAsync();
        await using var second = await secondTask;
        second.Should().NotBeNull();
    }

    [Fact]
    public async Task Timeout_throws_TimeoutException_while_lock_is_held()
    {
        var entityLock = new SqliteEntityLock();

        await using var first = await entityLock.Acquire("entity-1", TimeSpan.FromSeconds(2), CancellationToken.None);

        var act = async () => await entityLock.Acquire("entity-1", TimeSpan.FromMilliseconds(50), CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task Double_dispose_is_idempotent()
    {
        var entityLock = new SqliteEntityLock();

        var handle = await entityLock.Acquire("entity-1", TimeSpan.FromSeconds(2), CancellationToken.None);
        await handle.DisposeAsync();
        await handle.DisposeAsync();

        await using var reacquired = await entityLock.Acquire("entity-1", TimeSpan.FromSeconds(2), CancellationToken.None);
        reacquired.Should().NotBeNull();
    }
}
