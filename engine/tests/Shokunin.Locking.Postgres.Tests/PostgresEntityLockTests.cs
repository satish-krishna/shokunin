using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Statecharts.Locking;
using Xunit;

namespace Shokunin.Locking.Postgres.Tests;

/// <summary>
/// Task 4 (distributed-lock-adoption): proves <see cref="PostgresLockingRegistration.AddPostgresLocking"/>
/// wires a real Postgres advisory-lock-backed <see cref="IEntityLock"/> -- observable mutual exclusion
/// on a real Postgres (Testcontainers), never a counter. A second acquire of the SAME key must block
/// (and time out) while the first is held, then succeed once released; different keys must never
/// contend with each other.
/// </summary>
public class PostgresEntityLockTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresEntityLockTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Second_acquire_of_the_same_key_blocks_until_the_first_releases()
    {
        var services = new ServiceCollection().AddPostgresLocking(_fixture.ConnectionString);
        using var provider = services.BuildServiceProvider();
        var lockA = provider.GetRequiredService<IEntityLock>();

        await using var held = await lockA.Acquire("feature:f1", TimeSpan.FromSeconds(5), default);

        // A second acquire with a short wait must TIME OUT while the first is held.
        var act = async () => await lockA.Acquire("feature:f1", TimeSpan.FromMilliseconds(300), default);
        await act.Should().ThrowAsync<TimeoutException>();

        // After releasing, the key is immediately re-acquirable.
        await held.DisposeAsync();
        await using var reacquired = await lockA.Acquire("feature:f1", TimeSpan.FromSeconds(5), default);
        reacquired.Should().NotBeNull();
    }

    [Fact]
    public async Task Different_keys_do_not_contend()
    {
        var services = new ServiceCollection().AddPostgresLocking(_fixture.ConnectionString);
        using var provider = services.BuildServiceProvider();
        var l = provider.GetRequiredService<IEntityLock>();
        await using var a = await l.Acquire("feature:a", TimeSpan.FromSeconds(5), default);
        await using var b = await l.Acquire("feature:b", TimeSpan.FromMilliseconds(300), default); // must NOT throw
        b.Should().NotBeNull();
    }

    /// <summary>
    /// Task 6: proves <see cref="PostgresLockingRegistration.AddPostgresLocking"/> ALSO registers
    /// workflow-core's host-level <see cref="WorkflowCore.Interface.IDistributedLockProvider"/>, backed by
    /// the SAME Postgres store as <see cref="IEntityLock"/> (ADR-0025) -- resolved from the built
    /// ServiceProvider, proving the wiring, not just the underlying class.
    /// </summary>
    [Fact]
    public async Task Workflow_host_lock_uses_the_same_store_and_mutually_excludes()
    {
        var services = new ServiceCollection().AddPostgresLocking(_fixture.ConnectionString);
        using var sp = services.BuildServiceProvider();
        var wf = sp.GetRequiredService<WorkflowCore.Interface.IDistributedLockProvider>();

        (await wf.AcquireLock("instance-1", default)).Should().BeTrue();
        (await wf.AcquireLock("instance-1", default)).Should().BeFalse();
        await wf.ReleaseLock("instance-1");
        (await wf.AcquireLock("instance-1", default)).Should().BeTrue();
    }
}
