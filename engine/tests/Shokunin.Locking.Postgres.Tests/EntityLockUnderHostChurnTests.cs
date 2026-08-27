using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shokunin.Statecharts.Locking;
using Xunit;
using Xunit.Abstractions;
using MedallionLockProvider = Medallion.Threading.IDistributedLockProvider;

namespace Shokunin.Locking.Postgres.Tests;

/// <summary>
/// Issue #26 investigation. <c>PostgresEntityLockTests</c> proves mutual exclusion for a lock held
/// for milliseconds with nothing else touching the provider. Production does neither of those things:
/// <c>StatechartDispatcher.Dispatch</c> holds the per-entity lock across an entire
/// <c>RunWorkflowSync</c> (both steps, every activity launch), while workflow-core's host poller
/// hammers the SAME Medallion provider with zero-timeout acquire/release cycles at poll rate through
/// <see cref="WorkflowCoreDistributedLockProvider"/>.
/// </summary>
/// <remarks>
/// <para>
/// That combination is the untested one. <c>AddPostgresLocking</c> builds a single
/// <c>PostgresDistributedSynchronizationProvider</c> from a connection string, and DistributedLock's
/// connection multiplexing is ON by default in that mode: "rather than creating a new connection for
/// each held lock it is often possible to multiplex a shared connection so that that connection can
/// hold multiple locks at the same time." Postgres advisory locks are SESSION-scoped and re-entrant
/// within a session, so anything that lands a second acquisition of the same key on the connection
/// already holding it would be granted by Postgres itself.
/// </para>
/// <para>
/// This test asserts the property #26 needs and the existing suite never exercised: while one
/// <see cref="IEntityLock"/> handle is held and undisposed, NO second acquisition of that same key
/// can succeed, no matter what else is churning through the shared provider. On breach it captures a
/// <c>pg_locks</c> snapshot, because the three candidate causes are distinguishable only there --
/// zero advisory rows means the holding session died, one row means a re-entrant grant on a shared
/// session, and two rows on different backends means the key derivation is not what we think it is.
/// </para>
/// </remarks>
public class EntityLockUnderHostChurnTests : IClassFixture<PostgresFixture>
{
    private const string Key = "feature:f1";

    private readonly PostgresFixture _fixture;
    private readonly ITestOutputHelper _output;

    public EntityLockUnderHostChurnTests(PostgresFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Fact]
    public async Task A_held_entity_lock_stays_exclusive_while_the_workflow_host_churns_the_same_provider()
    {
        var services = new ServiceCollection().AddPostgresLocking(_fixture.ConnectionString);
        using var sp = services.BuildServiceProvider();

        var entityLock = sp.GetRequiredService<IEntityLock>();
        var medallion = sp.GetRequiredService<MedallionLockProvider>();
        var hostLocks = sp.GetRequiredService<WorkflowCore.Interface.IDistributedLockProvider>();

        await using var held = await entityLock.Acquire(Key, TimeSpan.FromSeconds(30), default);
        _output.WriteLine($"acquired, advisory rows now: {await AdvisorySnapshot()}");

        // Mimic the workflow-core host poller: zero-timeout try/release cycles on many distinct
        // instance ids through the SAME provider. This is the traffic that makes multiplexing
        // engage, and it is exactly what runs alongside a real dispatch.
        using var churnCts = new CancellationTokenSource();
        var churn = Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            var round = 0;
            while (!churnCts.IsCancellationRequested)
            {
                var id = $"instance-{worker}-{round++ % 16}";
                if (await hostLocks.AcquireLock(id, CancellationToken.None).ConfigureAwait(false))
                    await hostLocks.ReleaseLock(id).ConfigureAwait(false);
            }
        })).ToArray();

        var breaches = new List<string>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        var attempts = 0;
        while (DateTime.UtcNow < deadline)
        {
            attempts++;
            var second = await medallion.CreateLock(Key).TryAcquireAsync(TimeSpan.Zero).ConfigureAwait(false);
            if (second is not null)
            {
                breaches.Add($"attempt {attempts}: acquired '{Key}' while held. advisory rows: {await AdvisorySnapshot()}");
                await second.DisposeAsync().ConfigureAwait(false);
            }

            await Task.Delay(50).ConfigureAwait(false);
        }

        churnCts.Cancel();
        await Task.WhenAll(churn).ConfigureAwait(false);

        _output.WriteLine($"{attempts} attempts, {breaches.Count} breaches");
        foreach (var breach in breaches) _output.WriteLine(breach);

        breaches.Should().BeEmpty(
            "a held per-entity lock must stay exclusive for as long as its handle is undisposed; "
            + "a breach here is StatechartDispatcher losing the mutual exclusion ADR-0023 depends on");
    }


    /// <summary>
    /// The same property under the ingredient CI has and a workstation does not: a starved thread
    /// pool. <c>StaleReadGate</c> parks by BLOCKING a thread-pool thread synchronously, and the CI
    /// runner has two cores, so Medallion's own connection-management continuations queue behind
    /// whatever else is saturating the pool. If a held advisory lock can be lost that way, this is
    /// where it shows.
    /// </summary>
    [Fact]
    public async Task A_held_entity_lock_stays_exclusive_while_the_thread_pool_is_starved()
    {
        ThreadPool.GetMinThreads(out var minWorker, out var minIo);
        ThreadPool.SetMinThreads(1, 1);
        using var starveCts = new CancellationTokenSource();
        try
        {
            var services = new ServiceCollection().AddPostgresLocking(_fixture.ConnectionString);
            using var sp = services.BuildServiceProvider();

            var entityLock = sp.GetRequiredService<IEntityLock>();
            var medallion = sp.GetRequiredService<MedallionLockProvider>();

            await using var held = await entityLock.Acquire(Key, TimeSpan.FromSeconds(30), default);
            var atAcquire = await AdvisorySnapshot();
            _output.WriteLine($"acquired, advisory rows now: {atAcquire}");

            // Saturate the pool with SYNCHRONOUSLY blocked work items, exactly the shape the parked
            // gate has: not awaits, but threads sat on a wait handle.
            for (var i = 0; i < 64; i++)
                _ = Task.Run(() => starveCts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(12)));

            var breaches = new List<string>();
            var vanished = new List<string>();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
            var attempts = 0;
            while (DateTime.UtcNow < deadline)
            {
                attempts++;
                var snapshot = await AdvisorySnapshot().ConfigureAwait(false);
                if (snapshot == "NONE") vanished.Add($"attempt {attempts}: advisory row GONE while handle held");

                var second = await medallion.CreateLock(Key).TryAcquireAsync(TimeSpan.Zero).ConfigureAwait(false);
                if (second is not null)
                {
                    breaches.Add($"attempt {attempts}: acquired '{Key}' while held. advisory rows: {snapshot}");
                    await second.DisposeAsync().ConfigureAwait(false);
                }

                await Task.Delay(50).ConfigureAwait(false);
            }

            _output.WriteLine($"{attempts} attempts, {breaches.Count} breaches, {vanished.Count} vanished");
            foreach (var line in breaches.Concat(vanished)) _output.WriteLine(line);

            breaches.Should().BeEmpty("a held per-entity lock must stay exclusive even under a starved thread pool");
            vanished.Should().BeEmpty("Postgres must still report the advisory lock while the handle is undisposed");
        }
        finally
        {
            starveCts.Cancel();
            ThreadPool.SetMinThreads(minWorker, minIo);
        }
    }

    /// <summary>
    /// The advisory locks Postgres itself believes are held, with the backend holding each. The one
    /// observation that separates "the session died" from "the same session was granted it twice".
    /// </summary>
    private async Task<string> AdvisorySnapshot()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT pid, classid::bigint, objid::bigint, granted FROM pg_locks WHERE locktype = 'advisory' ORDER BY pid", conn);
        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);

        var rows = new List<string>();
        while (await reader.ReadAsync().ConfigureAwait(false))
            rows.Add($"(pid={reader.GetInt32(0)} classid={reader.GetInt64(1)} objid={reader.GetInt64(2)} granted={reader.GetBoolean(3)})");

        return rows.Count == 0 ? "NONE" : string.Join(" ", rows);
    }
}
