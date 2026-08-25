using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Locking.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 4 of Plan 3 -- the transparent-serialize gate, the complement to Plan 2's
/// <see cref="ConcurrentEventsSerializeTests"/>. That test proves two concurrent valid events
/// serialize CORRECTLY but not TRANSPARENTLY under the bare <c>seq</c> fence alone: the loser's
/// <see cref="ApplyTransitionStep"/> hits <see cref="Shokunin.Persistence.ConcurrencyException"/> and
/// the instance ends <c>Terminated</c>, its event silently dropped. This test proves the Plan 3
/// per-entity lock closes that gap: under the lock, BOTH concurrent events apply -- the loser blocks
/// on the lock, then re-runs its transition against the winner's new (post-write) state once it
/// acquires -- so the entity ends at <c>seq=2</c> with both hops logged and NEITHER instance
/// Terminated.
/// </summary>
/// <remarks>
/// <para>
/// <b>Order-independent by construction.</b> Both concurrent events are the SAME event,
/// <c>build.failed</c> -- <c>feature.statechart.json</c>'s unconditional self-loop
/// <c>build--&gt;build</c>, valid from <c>build</c> regardless of what the other event already did.
/// Whichever <see cref="StatechartDispatcher.Dispatch"/> call acquires the per-entity lock first
/// transitions <c>build</c> (seq 0) back to <c>build</c> (seq 1); the second, once it in turn
/// acquires the now-free lock, reloads the LIVE entity (seq 1, still <c>build</c>) and applies the
/// same self-loop again (seq 1 -&gt; seq 2). There is no "wrong order" to guard against -- either
/// dispatch can go first and the assertions still hold, which is what makes this test avoid the
/// racing-gate machinery <c>ConcurrentEventsSerializeTests</c> and <see cref="StaleEnterStateReadTests"/>
/// both need to force a specific interleaving.
/// </para>
/// <para>
/// <b>Driven through the dispatcher, not <c>host.StartWorkflow</c>.</b> The per-entity lock lives in
/// <see cref="StatechartDispatcher.Dispatch"/> (Task 3), so this test drives both events through
/// <see cref="IStatechartDispatcher"/> -- exactly the surface real callers use -- with the REAL
/// distributed lock (<see cref="PostgresLockingRegistration.AddPostgresLocking"/> -- Task 8 of the
/// distributed-lock-adoption plan swapped this substrate in for Redis), not the in-memory test
/// double, since lock transparency under a real distributed lock is precisely what is under test.
/// </para>
/// <para>
/// <b>Expected to pass immediately.</b> Task 3 already wired the lock into <c>Dispatch</c>; this test
/// pins the behavior it produces rather than driving new RED-to-GREEN work. If it instead fails with
/// <c>seq==1</c>, one logged hop, or a <c>Terminated</c> instance, the two <c>Dispatch</c> calls are
/// not both completing under the lock -- see whether <c>Dispatch</c> awaits its synchronous run to
/// completion and whether <c>Task.WhenAll</c> is actually observing both.
/// </para>
/// </remarks>
public class TransparentSerializeTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public TransparentSerializeTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>A launcher that does nothing -- this test asserts on the entity row and transition
    /// log only; build's activity launch is irrelevant to the lock-transparency question.</summary>
    private sealed class NoOpActivityLauncher : IActivityLauncher
    {
        public Task Launch(string activityId, EntityInstance entity) => Task.CompletedTask;
    }

    // ------------------------------------------------------------------------------------------
    // Host construction -- mirrors DispatcherLifecycleTests.BuildHost (post-Task-3 shape): the
    // real distributed lock, the real StatechartDispatcher, no test-double IEntityLock or IEntityStore.
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(
        string connectionString, StatechartDefinition def, IPathBinder binder)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IActivityLauncher, NoOpActivityLauncher>();

        // The real, distributed lock (Postgres advisory, Task 8) -- lock transparency is exactly
        // what this test proves, so the in-memory test double is deliberately not used here.
        services.AddPostgresLocking(connectionString);
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        // The footgun (Task 4 of Plan 2): every hand-built, DI-dependent step type
        // TransitionWorkflow references must be registered explicitly, or workflow-core silently
        // stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // ValidateScopes: true -- proves IEntityStore is resolved through a fresh scope inside each
        // step and inside the dispatcher (not captured as a singleton).
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Two_concurrent_valid_events_both_apply_transparently_under_the_lock_on_postgres()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var loader = new StatechartLoader();
        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var def = loader.Load(json);
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(connectionString, def, binder);

        using (var schemaScope = provider.CreateScope())
        {
            var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
            await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        // Seed "f1" directly in "build" (seq=0, riskLevel=high).
        using (var seedScope = provider.CreateScope())
        {
            var store = seedScope.ServiceProvider.GetRequiredService<IEntityStore>();
            store.Create(new EntityInstance
            {
                Id = "f1",
                EntityType = "feature",
                DefinitionId = "test-def",
                DefinitionVersion = 1,
                State = "build",
                Status = EntityStatus.InProgress,
                Data = new JObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 0,
            });
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();

        registry.RegisterWorkflow(TransitionWorkflow.Build());

        host.Start();
        try
        {
            var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

            // Both dispatched concurrently (NOT awaited in sequence) -- the per-entity lock
            // serializes them. build.failed is an unconditional self-loop build->build, valid
            // from "build" regardless of what the other event already did, so whichever Dispatch
            // wins the lock first, the second still applies cleanly from "build" once it acquires.
            var a = dispatcher.Dispatch("f1", new StateEvent("build.failed", By: "user:a"));
            var b = dispatcher.Dispatch("f1", new StateEvent("build.failed", By: "user:b"));
            await Task.WhenAll(a, b);

            using var scope = provider.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            var entity = store.Load("f1");
            var log = store.Log("f1");

            // Both applied: seq advanced by TWO, two log hops, none dropped. Under Plan 2's bare
            // seq fence alone (no lock) this would instead be seq=1 with one instance Terminated --
            // the behavior ConcurrentEventsSerializeTests documents and this test's remarks contrast
            // against.
            entity!.Seq.Should().Be(2);
            entity.State.Should().Be("build");
            log.Should().HaveCount(2);
            log.Should().OnlyContain(r => r.From == "build" && r.Event == "build.failed" && r.To == "build");
            log.Select(r => r.By).Should().BeEquivalentTo(new[] { "user:a", "user:b" });
        }
        finally
        {
            host.Stop();
        }
    }
}
