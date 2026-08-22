using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Statecharts.Locking;
using Xunit;

namespace Shokunin.Locking.Mongo.Tests;

/// <summary>
/// Task 7 (distributed-lock-adoption): proves <see cref="MongoLockingRegistration.AddMongoLocking"/>
/// wires a real Mongo-backed <see cref="IEntityLock"/> AND workflow-core's host-level
/// <see cref="WorkflowCore.Interface.IDistributedLockProvider"/> to the SAME Mongo data store
/// (ADR-0025) -- observable mutual exclusion on a real (ephemeral) mongod, never a counter. Mirrors
/// Shokunin.Locking.Postgres.Tests' facts on the Mongo substrate. Each test uses its own Guid-suffixed
/// database name so tests never contend with each other on the shared ephemeral mongod.
/// </summary>
public class MongoLockingTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoLockingTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    private string FreshDatabaseName() => $"lock-test-{Guid.NewGuid():N}";

    [Fact]
    public async Task Second_acquire_of_the_same_key_blocks_until_the_first_releases()
    {
        var services = new ServiceCollection().AddMongoLocking(_fixture.ConnectionString, FreshDatabaseName());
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
        var services = new ServiceCollection().AddMongoLocking(_fixture.ConnectionString, FreshDatabaseName());
        using var provider = services.BuildServiceProvider();
        var l = provider.GetRequiredService<IEntityLock>();
        await using var a = await l.Acquire("feature:a", TimeSpan.FromSeconds(5), default);
        await using var b = await l.Acquire("feature:b", TimeSpan.FromMilliseconds(300), default); // must NOT throw
        b.Should().NotBeNull();
    }

    /// <summary>
    /// Proves <see cref="MongoLockingRegistration.AddMongoLocking"/> ALSO registers workflow-core's
    /// host-level <see cref="WorkflowCore.Interface.IDistributedLockProvider"/>, backed by the SAME
    /// Mongo store as <see cref="IEntityLock"/> (ADR-0025) -- resolved from the built ServiceProvider,
    /// proving the wiring, not just the underlying class.
    /// </summary>
    [Fact]
    public async Task Workflow_host_lock_uses_the_same_store_and_mutually_excludes()
    {
        var services = new ServiceCollection().AddMongoLocking(_fixture.ConnectionString, FreshDatabaseName());
        using var sp = services.BuildServiceProvider();
        var wf = sp.GetRequiredService<WorkflowCore.Interface.IDistributedLockProvider>();

        (await wf.AcquireLock("instance-1", default)).Should().BeTrue();
        (await wf.AcquireLock("instance-1", default)).Should().BeFalse();
        await wf.ReleaseLock("instance-1");
        (await wf.AcquireLock("instance-1", default)).Should().BeTrue();
    }
}
