using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shokunin.Statecharts.Locking;
using Xunit;
using Xunit.Abstractions;

namespace Shokunin.Locking.Postgres.Tests;

/// <summary>
/// Issue #26. The statechart per-entity lock and workflow-core's host lock must not share a Postgres
/// backend, because a Postgres advisory lock dies with the session that took it and those two locks
/// have opposite lifetimes.
/// </summary>
/// <remarks>
/// <para>
/// The entity lock is held for the whole of a <c>RunWorkflowSync</c> -- both steps, the activity
/// launch, and any escalation arming. Workflow-core's host lock is the opposite: zero-timeout
/// try/release cycles at poll rate, one per instance per poll. DistributedLock's connection
/// multiplexing is on by default for a connection-string provider and is designed for the second
/// shape, so a single provider serving both puts a long-held lock on a connection that high-churn
/// traffic is constantly acquiring and releasing against.
/// </para>
/// <para>
/// That sharing was observed directly before this test existed: a <c>pg_locks</c> snapshot taken
/// mid-dispatch showed ONE backend holding both advisory keys while a second backend waited
/// ungranted on the entity key. Issue #26's instrumented CI failure then showed the consequence --
/// <c>advisory locks: NONE; probe: ACQUIRABLE (nothing holds it)</c> while a transition sat parked
/// inside <c>EnterStateStep</c>, which is inside the lock. The holding session had gone, taking a
/// lock whose handle was still open with it, and a second dispatch legitimately acquired it.
/// </para>
/// <para>
/// This asserts the structural property rather than the symptom, because the symptom is a race that
/// reproduces roughly one run in four. If the two locks live on different backends, one workload's
/// connection cannot take the other's lock down with it.
/// </para>
/// </remarks>
public class EntityLockConnectionIsolationTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;
    private readonly ITestOutputHelper _output;

    public EntityLockConnectionIsolationTests(PostgresFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Fact]
    public async Task The_entity_lock_does_not_share_a_backend_with_the_workflow_host_lock()
    {
        var services = new ServiceCollection().AddPostgresLocking(_fixture.ConnectionString);
        using var sp = services.BuildServiceProvider();

        var entityLock = sp.GetRequiredService<IEntityLock>();
        var hostLocks = sp.GetRequiredService<WorkflowCore.Interface.IDistributedLockProvider>();

        await using var held = await entityLock.Acquire("feature:isolation", TimeSpan.FromSeconds(30), default);
        (await hostLocks.AcquireLock("instance-isolation", default)).Should().BeTrue();

        try
        {
            var backends = await AdvisoryBackends();
            _output.WriteLine($"advisory locks held by backends: {string.Join(", ", backends)}");

            backends.Should().HaveCountGreaterThanOrEqualTo(2,
                "the per-entity lock and workflow-core's host lock must be held on separate Postgres "
                + "sessions -- an advisory lock dies with its session, and a long-held entity lock "
                + "sharing a connection with poll-rate host-lock churn is issue #26's mechanism");
        }
        finally
        {
            await hostLocks.ReleaseLock("instance-isolation");
        }
    }

    /// <summary>The distinct backend process ids currently holding a granted advisory lock.</summary>
    private async Task<IReadOnlyCollection<int>> AdvisoryBackends()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT DISTINCT pid FROM pg_locks WHERE locktype = 'advisory' AND granted", conn);
        await using var reader = await cmd.ExecuteReaderAsync();

        var pids = new HashSet<int>();
        while (await reader.ReadAsync()) pids.Add(reader.GetInt32(0));
        return pids;
    }
}
