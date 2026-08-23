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
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// The precise mechanism behind ADR-0022's carry-forward (a): "<c>EnterStateStep</c> acts on the
/// LIVE entity, unguarded against a concurrent epoch advance... a second valid event can advance the
/// entity BETWEEN <see cref="ApplyTransitionStep"/>'s write and this launch, so
/// <see cref="EnterStateStep"/> launches against the moved-on state." This is a DIFFERENT race than
/// <see cref="DoubleLaunchSerializeTests"/> (which races two dispatches of the SAME event against the
/// SAME starting <c>seq</c> -- a race <see cref="ApplyTransitionStep"/>'s atomic, seq-fenced
/// <c>SaveWithLog</c> already closes by itself, lock or no lock, since only one writer can ever win a
/// given starting <c>seq</c> and the loser <c>Terminate</c>s before reaching
/// <see cref="EnterStateStep"/> at all -- see that class's own remarks). THIS race needs no write
/// conflict at all: TWO DIFFERENT, both individually VALID transitions (<c>plan--&gt;build</c> then
/// <c>build--&gt;test</c>), where the FIRST transition's <see cref="EnterStateStep"/> (a separate
/// pointer, downstream of its own <see cref="ApplyTransitionStep"/>) is delayed long enough for the
/// SECOND transition to run to completion first. When the first, delayed <c>EnterStateStep</c>
/// finally re-reads the entity, it is no longer "build" (what its OWN transition entered) -- it is
/// "test" (what the second transition already moved it to) -- so it launches "test-wf" a SECOND,
/// redundant time (the second transition's own <c>EnterStateStep</c> already launched it once), while
/// "build-wf" -- the activity the first transition's OWN entry rightfully owns -- is never launched
/// at all.
/// </summary>
/// <remarks>
/// <para>
/// <b>Forcing the delay deterministically.</b> <see cref="StaleReadGate"/> blocks exactly the SECOND
/// <see cref="IEntityStore.Load"/> call for the racing entity id (the first call is the first
/// transition's own <see cref="ApplyTransitionStep"/>, uncontested; the second is that SAME
/// transition's <see cref="EnterStateStep"/>) until the test releases it -- every other Load call
/// (the second transition's own two Loads) passes straight through unaffected. This is a different
/// gating point than <c>ConcurrentEventsSerializeTests</c>' <c>RacingGate</c> (which blocks the first
/// TWO Load calls to force a race at the SAME starting <c>seq</c>): here there is no write race at
/// all, only a staleness window between two of ONE transition's own steps.
/// </para>
/// <para>
/// <b>RED (<see cref="Without_the_per_entity_lock_a_delayed_EnterStateStep_redundantly_launches_against_the_moved_on_state"/>).</b>
/// Drives both transitions directly via <c>host.StartWorkflow</c> -- exactly what the OLD,
/// fire-and-forget <c>StatechartDispatcher.Dispatch</c> did (no lock, no synchronous run) -- so
/// nothing stops the second transition from running to completion while the first's
/// <c>EnterStateStep</c> sits parked on the gate. This is the architectural gap the per-entity lock
/// exists to close; it is not itself a <see cref="StatechartDispatcher"/> test (it deliberately
/// bypasses the dispatcher), so it stays green permanently as the documented "here is the bug the
/// lock prevents" pin, mirroring how <c>ConcurrentEventsSerializeTests</c> documents Plan 2's
/// "correct but not transparent" seq-fence-alone behavior.
/// </para>
/// <para>
/// <b>GREEN (<see cref="With_the_per_entity_lock_the_same_forced_gate_cannot_produce_a_stale_redundant_launch"/>).</b>
/// Drives both transitions through <see cref="StatechartDispatcher.Dispatch"/> instead. The second
/// dispatch is started concurrently (un-awaited) immediately after the gate reports the first
/// transition's <c>EnterStateStep</c> is parked -- and is proven to make NO progress at all (the
/// entity provably does not advance) for as long as the first dispatch holds the per-entity lock,
/// because the second dispatch cannot even acquire the lock, let alone run its own
/// <see cref="ApplyTransitionStep"/>, until the first's entire <c>RunWorkflowSync</c> (both steps)
/// completes and releases it. Releasing the gate therefore always unblocks the FIRST transition's
/// <c>EnterStateStep</c> onto ITS OWN, still-current state ("build") -- never a moved-on one -- so it
/// launches "build-wf" correctly, once; only then does the second dispatch proceed, launching
/// "test-wf" correctly, once. No redundant launch is possible BY CONSTRUCTION, not by luck.
/// </para>
/// </remarks>
public class StaleEnterStateReadTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public StaleEnterStateReadTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public const string LaunchMarkerPrefix = "activity.launched:";

    /// <summary>Records each activity launch as a durable marker (same shape as
    /// <see cref="DoubleLaunchSerializeTests"/>' own launcher double) -- countable rows, not an
    /// internal counter.</summary>
    private sealed class MarkerActivityLauncher : IActivityLauncher
    {
        private readonly IServiceScopeFactory _scopeFactory;
        public MarkerActivityLauncher(IServiceScopeFactory scopeFactory) => _scopeFactory = scopeFactory;

        public Task Launch(string activityId, EntityInstance entity)
        {
            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            store.AppendLog(new TransitionRecord(
                PseudoKey.New(), entity.Id, entity.Seq, "LAUNCH", $"{LaunchMarkerPrefix}{activityId}", null,
                "LAUNCH", null, DateTimeOffset.UtcNow));
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Blocks exactly the SECOND <see cref="IEntityStore.Load"/> call for the racing entity id (a
    /// synchronous, thread-blocking wait -- mirroring <c>ConcurrentEventsSerializeTests.RacingGate</c>'s
    /// own use of a blocking rendezvous) until <see cref="Release"/> is called. Every other call (the
    /// first, and the third/fourth from a second, independent transition) passes straight through.
    /// </summary>
    private sealed class StaleReadGate(string entityId)
    {
        private int _count;
        private readonly TaskCompletionSource _blockedAtSecondCall =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void MaybeBlock(string id)
        {
            if (id != entityId) return;
            if (Interlocked.Increment(ref _count) == 2)
            {
                _blockedAtSecondCall.TrySetResult();
                _released.Task.Wait(TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
            }
        }

        /// <summary>Completes once the second Load call has arrived and is parked -- the signal the
        /// test waits on before it is safe to drive the second transition (or, in the GREEN test,
        /// before it is safe to assert the second dispatch is genuinely blocked at the lock).</summary>
        public Task WaitUntilBlocked() => _blockedAtSecondCall.Task;

        public void Release() => _released.TrySetResult();
    }

    private sealed class StaleReadEntityStore(EfEntityStore inner, StaleReadGate gate) : IEntityStore
    {
        public EntityInstance? Load(string id)
        {
            gate.MaybeBlock(id);
            return inner.Load(id);
        }

        public void Create(EntityInstance entity) => inner.Create(entity);
        public void Save(EntityInstance entity) => inner.Save(entity);
        public void AppendLog(TransitionRecord record) => inner.AppendLog(record);
        public void SaveWithLog(EntityInstance entity, TransitionRecord record) => inner.SaveWithLog(entity, record);
        public System.Collections.Generic.IReadOnlyList<TransitionRecord> Log(string id) => inner.Log(id);
    }

    // ------------------------------------------------------------------------------------------
    // Host construction. `wireDispatcher: false` (RED) omits IStatechartDispatcher/IEntityLock
    // entirely -- the test drives host.StartWorkflow directly, exactly mirroring the OLD
    // fire-and-forget Dispatch's own execution surface. `wireDispatcher: true` (GREEN) adds the
    // real distributed lock (Postgres advisory, Task 8) + StatechartDispatcher on top of the same
    // racing store.
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(
        string connectionString, StatechartDefinition def, IPathBinder binder,
        StaleReadGate gate, bool wireDispatcher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IActivityLauncher, MarkerActivityLauncher>();

        services.AddSingleton(gate);
        services.AddScoped<IEntityStore>(sp => new StaleReadEntityStore(
            new EfEntityStore(sp.GetRequiredService<StatechartDbContext>(), new NpgsqlUniqueViolationClassifier()),
            sp.GetRequiredService<StaleReadGate>()));

        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        if (wireDispatcher)
        {
            services.AddPostgresLocking(connectionString);
            services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();
        }

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Without_the_per_entity_lock_a_delayed_EnterStateStep_redundantly_launches_against_the_moved_on_state()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var loader = new StatechartLoader();
        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var def = loader.Load(json);
        var binder = new BinderRegistry().Resolve("jmespath");

        var gate = new StaleReadGate("f1");
        using var provider = BuildHost(connectionString, def, binder, gate, wireDispatcher: false);

        using (var schemaScope = provider.CreateScope())
        {
            var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
            await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        using (var seedScope = provider.CreateScope())
        {
            var store = seedScope.ServiceProvider.GetRequiredService<IEntityStore>();
            store.Create(new EntityInstance
            {
                Id = "f1",
                EntityType = "feature",
                State = "plan",
                Status = EntityStatus.WaitingOnHuman,
                Data = new JObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 0,
            });
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        registry.RegisterWorkflow(TransitionWorkflow.Build());

        host.Start();
        try
        {
            // Transition 1: plan -> build. Fire-and-forget, exactly like the OLD Dispatch -- this
            // call returns long before EnterStateStep even starts.
            var t1Id = await host.StartWorkflow(TransitionWorkflow.Id, new StateEventInput
            {
                EntityId = "f1",
                Type = "prd.approved",
                By = "user:a",
            });

            // Wait until transition 1's OWN EnterStateStep has issued its Load call and is parked --
            // ApplyTransitionStep's write (plan->build, seq 0->1) has already landed by this point.
            await gate.WaitUntilBlocked();

            // Transition 2: build -> test (build.succeeded, guarded on riskLevel=='high', which this
            // entity is). A second, entirely independent, entirely VALID transition -- also
            // fire-and-forget, also bypassing any lock.
            var t2Id = await host.StartWorkflow(TransitionWorkflow.Id, new StateEventInput
            {
                EntityId = "f1",
                Type = "build.succeeded",
                By = "user:b",
            });

            var instance2 = await Poll.UntilComplete(persistence, t2Id, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
            instance2.Status.Should().Be(WorkflowStatus.Complete);

            // Confirm transition 2 fully landed (its own legitimate "test-wf" launch included)
            // BEFORE releasing transition 1's parked EnterStateStep.
            EntityInstance? afterT2 = null;
            System.Collections.Generic.IReadOnlyList<TransitionRecord> logAfterT2 = Array.Empty<TransitionRecord>();
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(20));
            while (DateTime.UtcNow < deadline)
            {
                using var pollScope = provider.CreateScope();
                var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
                afterT2 = store.Load("f1");
                logAfterT2 = store.Log("f1");
                if (afterT2 is { State: "test" } && logAfterT2.Any(r => r.Event == $"{LaunchMarkerPrefix}test-wf")) break;
                await Task.Delay(200);
            }
            afterT2.Should().NotBeNull();
            afterT2!.State.Should().Be("test");

            // Release transition 1's stale EnterStateStep. It re-reads the LIVE entity -- now "test",
            // not "build" -- and launches "test-wf" a SECOND time.
            gate.Release();

            var instance1 = await Poll.UntilComplete(persistence, t1Id, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
            instance1.Status.Should().Be(WorkflowStatus.Complete);

            using var finalScope = provider.CreateScope();
            var finalStore = finalScope.ServiceProvider.GetRequiredService<IEntityStore>();
            var log = finalStore.Log("f1");

            var testWfLaunches = log.Count(r => r.Event == $"{LaunchMarkerPrefix}test-wf");
            var buildWfLaunches = log.Count(r => r.Event == $"{LaunchMarkerPrefix}build-wf");

            // THE bug: "test-wf" launched twice (transition 2's own legitimate launch, plus
            // transition 1's stale redundant one), while "build-wf" -- transition 1's OWN rightful
            // target -- is never launched at all. This is carry-forward (a) reproduced directly,
            // without the per-entity lock in the picture at all.
            testWfLaunches.Should().Be(2, "the stale, delayed EnterStateStep re-reads the MOVED-ON state and redundantly re-launches its activity");
            buildWfLaunches.Should().Be(0, "the delayed EnterStateStep never actually launches the activity its OWN transition entered");
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task With_the_per_entity_lock_the_same_forced_gate_cannot_produce_a_stale_redundant_launch()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var loader = new StatechartLoader();
        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var def = loader.Load(json);
        var binder = new BinderRegistry().Resolve("jmespath");

        var gate = new StaleReadGate("f1");
        using var provider = BuildHost(
            connectionString, def, binder, gate, wireDispatcher: true);

        using (var schemaScope = provider.CreateScope())
        {
            var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
            await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

        registry.RegisterWorkflow(TransitionWorkflow.Build());

        host.Start();
        try
        {
            await dispatcher.Create("f1", new JObject { ["title"] = "Some feature", ["riskLevel"] = "high" });

            // Dispatch 1 (plan -> build): un-awaited -- it acquires the per-entity lock, runs
            // ApplyTransitionStep, then EnterStateStep's Load call parks on the SAME gate as the RED
            // test, still holding the lock.
            var d1 = dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:a"));

            await gate.WaitUntilBlocked();

            // Dispatch 2 (build.succeeded), fired concurrently while dispatch 1 still holds the
            // lock: it cannot even acquire the lock yet, let alone run its own ApplyTransitionStep.
            var d2 = dispatcher.Dispatch("f1", new StateEvent("build.succeeded", By: "user:b"));

            // Prove dispatch 2 is genuinely blocked at the LOCK (not merely "hasn't gotten to it
            // yet"): the entity must still be exactly what dispatch 1's OWN transition produced,
            // untouched, for a real window of time.
            await Task.Delay(TimeSpan.FromSeconds(2));
            using (var checkScope = provider.CreateScope())
            {
                var store = checkScope.ServiceProvider.GetRequiredService<IEntityStore>();
                var stillParked = store.Load("f1");
                stillParked.Should().NotBeNull();
                stillParked!.State.Should().Be("build");
                stillParked.Seq.Should().Be(1);
                store.Log("f1").Should().NotContain(r => r.Event == "build.succeeded");
            }

            // Release: dispatch 1's EnterStateStep re-reads the entity -- still "build" (dispatch 2
            // never got a chance to touch it) -- and launches "build-wf" correctly, once. Dispatch 1
            // then completes and releases the lock; only then can dispatch 2 proceed.
            gate.Release();

            await Task.WhenAll(d1, d2);

            using var finalScope = provider.CreateScope();
            var finalStore = finalScope.ServiceProvider.GetRequiredService<IEntityStore>();
            var entity = finalStore.Load("f1");
            var log = finalStore.Log("f1");

            entity.Should().NotBeNull();
            entity!.State.Should().Be("test");
            entity.Seq.Should().Be(2);

            // Exactly the two real transition hops (the log also carries the two launch-marker rows
            // asserted separately below -- this filters those out to isolate the real hops).
            var realHops = log.Where(r => !r.Event.StartsWith(LaunchMarkerPrefix)).ToArray();
            realHops.Should().HaveCount(2);
            realHops.Should().ContainSingle(r => r.From == "plan" && r.Event == "prd.approved" && r.To == "build");
            realHops.Should().ContainSingle(r => r.From == "build" && r.Event == "build.succeeded" && r.To == "test");

            // No redundancy, no loss: exactly one launch per legitimate entry -- the SAME forced
            // gate that produced a stale, redundant launch in the RED test cannot do so here, because
            // the lock makes the staleness window impossible to reach in the first place.
            log.Count(r => r.Event == $"{LaunchMarkerPrefix}build-wf").Should().Be(1);
            log.Count(r => r.Event == $"{LaunchMarkerPrefix}test-wf").Should().Be(1);
        }
        finally
        {
            host.Stop();
        }
    }
}
