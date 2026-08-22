using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Statecharts.Locking;
using StackExchange.Redis;
using Xunit;

namespace Shokunin.Statecharts.Redis.Tests;

/// <summary>
/// Proves <see cref="RedisEntityLock"/> against a real Redis container (Testcontainers) -- four of the
/// five facts from the Plan 3 Task 1 brief: acquire/release round-trip, contention timeout, release-
/// then-reacquire, and cross-key independence. The fifth (TTL self-expiry) no longer applies now that
/// <see cref="IEntityLock.Acquire"/> dropped its per-call ttl (this task's reshape) -- lease lifetime
/// is a fixed internal detail of this throwaway implementation (deleted in Task 8), not a caller-
/// observable contract, so there is nothing left here for a test to exercise. Each test uses a unique
/// key so the class can run without cross-test contention.
/// </summary>
public sealed class RedisEntityLockTests : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1);

    private readonly RedisFixture _fixture;
    private IConnectionMultiplexer _redis = null!;
    private RedisEntityLock _lock = null!;

    public RedisEntityLockTests(RedisFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        _redis = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        _lock = new RedisEntityLock(_redis);
    }

    public Task DisposeAsync()
    {
        _redis.Dispose();
        return Task.CompletedTask;
    }

    private static string NewKey() => $"test-{Guid.NewGuid():N}";

    [Fact]
    public async Task Acquire_on_free_key_returns_handle_and_dispose_frees_it_for_immediate_reacquire()
    {
        var key = NewKey();

        var handle = await _lock.Acquire(key, Wait, CancellationToken.None);
        await handle.DisposeAsync();

        // Freed immediately -- this should not need to wait out any part of `wait`.
        var second = await _lock.Acquire(key, Wait, CancellationToken.None);
        await second.DisposeAsync();
    }

    [Fact]
    public async Task Second_acquire_on_held_key_throws_timeout_once_wait_elapses()
    {
        var key = NewKey();
        await using var first = await _lock.Acquire(key, Wait, CancellationToken.None);

        Func<Task> act = () => _lock.Acquire(key, Wait, CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task After_first_handle_disposed_second_acquire_on_same_key_succeeds()
    {
        var key = NewKey();
        var first = await _lock.Acquire(key, Wait, CancellationToken.None);
        await first.DisposeAsync();

        await using var second = await _lock.Acquire(key, Wait, CancellationToken.None);
    }

    [Fact]
    public async Task Different_keys_never_contend()
    {
        var keyA = NewKey();
        var keyB = NewKey();

        var acquireA = _lock.Acquire(keyA, Wait, CancellationToken.None);
        var acquireB = _lock.Acquire(keyB, Wait, CancellationToken.None);

        await Task.WhenAll(acquireA, acquireB);

        await using var handleA = await acquireA;
        await using var handleB = await acquireB;

        handleA.Should().NotBeNull();
        handleB.Should().NotBeNull();
    }
}
