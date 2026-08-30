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
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 10 of the statechart-durability plan -- the concurrency-serialize gate: two valid events for
/// ONE entity, applied concurrently, must serialize with no lost update and no torn read. Plan 2
/// relies on the optimistic <c>seq</c> fence alone (the fenced distributed lock is Plan 3); this test
/// proves the fence rejects the lost update on real Postgres.
/// </summary>
/// <remarks>
/// <para>
/// <b>Absent the Plan 3 lock, this is acceptable, not transparent, serialization.</b> The loser's
/// <see cref="ApplyTransitionStep"/> surfaces <see cref="ConcurrencyException"/> and -- per Task 10's
/// <see cref="TransitionWorkflow"/> <c>ErrorBehavior=Terminate</c> choice -- that instance ends
/// <see cref="WorkflowStatus.Terminated"/> rather than transparently retrying onto the winner's new
/// state. That is the CORRECT, documented Plan 2 behavior: the entity row is never torn or
/// double-written, but the loser's event is simply dropped, not silently re-applied. Plan 3's fenced
/// lock is what turns this into transparent serialization (the loser blocks, then applies cleanly
/// onto the new state, instead of failing) -- a throughput/UX improvement, not a correctness one --
/// and <see cref="TransparentSerializeTests"/> is the proof that it does: driven through the
/// lock-wired <see cref="StatechartDispatcher"/> instead of raw <c>host.StartWorkflow</c>, the SAME
/// shape of concurrent-valid-events race ends with BOTH applying (<c>seq=2</c>, two logged hops,
/// neither instance <see cref="WorkflowStatus.Terminated"/>) instead of one dropping here.
/// Correctness -- the thing THIS test proves -- already holds under the bare <c>seq</c> fence alone.
/// </para>
/// <para>
/// <b>Forcing the race deterministically.</b> workflow-core's <c>WorkflowConsumer</c> dispatches
/// dequeued, runnable instances to up to <c>Math.Max(Environment.ProcessorCount, 4)</c> concurrent
/// worker tasks by default (decompile-confirmed, <c>WorkflowOptions.MaxConcurrentWorkflows</c>/
/// <c>QueueConsumer.Execute</c>, WorkflowCore.dll 3.14.0), so two <see cref="TransitionWorkflow"/>
/// instances for the SAME entity genuinely CAN run concurrently -- but nothing guarantees they will
/// both load the entity at the SAME pre-write <c>seq</c> rather than happening to run one after the
/// other. <see cref="RacingEntityStore"/> (an <see cref="IEntityStore"/> decorator swapped in for
/// <see cref="EfEntityStore"/> in this test's DI container only) closes that gap: for the FIRST TWO
/// <c>Load</c> calls on the racing entity id it performs the underlying read, then holds the caller on
/// a two-party <see cref="Barrier"/> until both have read, and releases both together. All Load calls
/// past the first two (e.g. <see cref="EnterStateStep"/>'s own Load, or this test's own polling) pass
/// straight through, un-gated.
/// </para>
/// <para>
/// <b>Why the rendezvous is AFTER the read, not before it.</b> Blocking before the read synchronizes
/// the two threads' ARRIVAL, not their OBSERVATION: once released, each thread still has its own read
/// to perform, so on a loaded two-core runner one can be descheduled while the other completes an
/// entire read-modify-write, leaving the second thread to legitimately observe the already-advanced
/// <c>seq</c> and no race at all (observed on CI: both released within the same millisecond, one
/// committing <c>seq 0-&gt;1</c>, the other losing ~19ms to scheduling and then committing
/// <c>seq 1-&gt;2</c>). Blocking after the read is airtight instead: no instance can write before its
/// own <c>Load</c> has returned, so a barrier placed between the read and the return guarantees both
/// instances hold the same pre-write <c>seq</c> before either is released.
/// </para>
/// <para>
/// <b>Two valid events, not one repeated.</b> The entity is seeded in <c>feature.statechart.json</c>'s
/// <c>build</c> state (<c>riskLevel: high</c>), which accepts TWO different events from that one
/// state: <c>build.succeeded</c> (guarded, routes to <c>test</c> for a high-risk feature) and
/// <c>build.failed</c> (unconditional self-loop back to <c>build</c>). Both resolve to a genuine,
/// distinct transition at <c>seq=0</c> -- exactly the "two valid events... race" scenario the task
/// brief describes, and closer to a real double-submit than dispatching the same event twice.
/// </para>
/// </remarks>
public abstract class ConcurrentEventsSerializeTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    // ------------------------------------------------------------------------------------------
    // The race-forcing test doubles.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// A two-party rendezvous, keyed to one entity id: the first two <see cref="IEntityStore.Load"/>
    /// calls for that id are held, after their read has completed, until both have arrived, then
    /// released together. Every call after the first two is a no-op pass-through. Registered as a DI
    /// SINGLETON so its state (the counter, the <see cref="Barrier"/>) is shared across the per-scope
    /// <see cref="RacingEntityStore"/> instances each <see cref="ApplyTransitionStep"/> resolves
    /// through its own fresh <see cref="IServiceScopeFactory"/> scope.
    /// </summary>
    private sealed class RacingGate(string entityId)
    {
        /// <summary>
        /// The barrier budget. Deliberately a quarter of the poll budget the test waits on, and
        /// scaled by the same factor: this is a guard that should never fire in a healthy run, so it
        /// must widen with the waits it guards or the margin inverts under a CI timeout scale. It
        /// must also stay well clear of the poll budget, because the barrier blocks a workflow-core
        /// worker thread -- a barrier that outlasts the poll turns "the race was never forced" into
        /// an unexplained pair of still-Runnable instances.
        /// </summary>
        private static readonly TimeSpan BarrierBudget = TestTimeouts.ToFinish(TimeSpan.FromSeconds(5));

        private readonly Barrier _barrier = new(2);
        private int _armed;
        private int _timedOut;

        /// <summary>True once a party gave up waiting for its counterpart, meaning the race this test
        /// depends on was never forced. A guard, not a diagnostic: the test asserts on it, because the
        /// alternative symptom is an opaque pair of non-terminal workflow statuses.</summary>
        public bool TimedOut => Volatile.Read(ref _timedOut) != 0;

        public void MaybeBlock(string id)
        {
            if (id == entityId && Interlocked.Increment(ref _armed) <= 2)
            {
                if (!_barrier.SignalAndWait(BarrierBudget))
                {
                    Interlocked.Exchange(ref _timedOut, 1);
                }
            }
        }
    }

    /// <summary>
    /// An <see cref="IEntityStore"/> decorator over a real, scope-owned <see cref="EfEntityStore"/>:
    /// every other member delegates straight through unchanged; <see cref="Load"/> alone reads first
    /// and then consults the shared <see cref="RacingGate"/> before returning. That order is the whole
    /// point -- see this test class's remarks on why the rendezvous is after the read.
    /// </summary>
    private sealed class RacingEntityStore(IEntityStore inner, RacingGate gate) : IEntityStore
    {
        public EntityInstance? Load(string id)
        {
            // Read first: no caller can write before its own Load returns, so holding the caller here,
            // with the entity already in hand, is what makes both parties observe the same pre-write
            // seq. Rendezvousing before the read would synchronize arrival only.
            var entity = inner.Load(id);
            gate.MaybeBlock(id);
            return entity;
        }

        public void Create(EntityInstance entity) => inner.Create(entity);
        public void Save(EntityInstance entity) => inner.Save(entity);
        public void AppendLog(TransitionRecord record) => inner.AppendLog(record);
        public void SaveWithLog(EntityInstance entity, TransitionRecord record) => inner.SaveWithLog(entity, record);
        public System.Collections.Generic.IReadOnlyList<TransitionRecord> Log(string id) => inner.Log(id);
    }

    /// <summary>A launcher that does nothing -- this test asserts on the entity row and transition
    /// log only, never on activity launches, so no observable side effect is needed here.</summary>
    private sealed class NoOpActivityLauncher : IActivityLauncher
    {
        public Task Launch(string activityId, EntityInstance entity) => Task.CompletedTask;
    }

    // ------------------------------------------------------------------------------------------
    // Host construction -- mirrors DurableTransitionTests.BuildHost, minus the loader plumbing
    // (this test needs no observer workflow), with IEntityStore swapped for the racing decorator.
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(
        IStatechartBackend backend, string json, IPathBinder binder, RacingGate gate)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        backend.AddPersistence(services, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(TestCatalog.Over(json));
        services.AddSingleton(binder);
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IActivityLauncher, NoOpActivityLauncher>();

        // The footgun (Task 4): every hand-built, DI-dependent step type TransitionWorkflow
        // references MUST be registered explicitly, or workflow-core silently stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // Decorates the entity store the backend's own persistence registration provides,
        // with the race-forcing decorator, wrapping whatever store the backend registered rather
        // than constructing a second one beside it -- only Load()'s timing is altered, nothing about
        // how a write is fenced or committed, and nothing here names a provider.
        services.AddSingleton(gate);
        services.DecorateEntityStore((inner, sp) => new RacingEntityStore(inner, sp.GetRequiredService<RacingGate>()));

        // ValidateScopes: true -- proves IEntityStore is resolved through a fresh scope inside each
        // step (not captured as a singleton), since the entity store is registered Scoped.
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    // Quarantined by GitHub issue #50: the two-party barrier intermittently fails to rendezvous on
    // CI, so only one instance reaches Load and no race is forced. Seen on both providers. The
    // blocking CI job excludes this trait and the non-blocking flaky-quarantine job runs it, so the
    // sample keeps growing without a known intermittent gating unrelated work. Delete this trait
    // when #50 closes.
    //
    // The failing assertion is the test's own GUARD, not the property under test -- it is correctly
    // refusing to report a pass it did not earn. Do NOT "fix" this by widening the barrier timeout
    // until the cause is known: that would turn a guard which currently refuses a fake pass into one
    // that silently allows it, which is the exact failure mode this suite is written against.
    //
    // Cost of the quarantine, stated squarely: this fact is the direct proof of the seq-fence
    // no-lost-update property, so while it is quarantined nothing in the blocking job proves that
    // fence serializes two concurrent valid events.
    [Fact]
    [Trait("Stability", "Flaky")]
    public async Task Two_concurrent_valid_events_on_one_entity_serialize_via_the_seq_fence_no_lost_update()
    {
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        var gate = new RacingGate("f1");
        using var provider = BuildHost(backend, json, binder, gate);

        await backend.InitializeSchema(provider);

        // Seed directly in "build" (seq=0, riskLevel=high) -- Create() is never gated by RacingGate,
        // only Load() is, so seeding is unaffected by the race machinery.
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
                CreatedUtc = DateTime.UtcNow,
            });
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        registry.RegisterWorkflow(TransitionWorkflow.Build());

        host.Start();
        try
        {
            // Two DIFFERENT valid events from "build": build.succeeded (high-risk -> test) and
            // build.failed (-> build, self-loop). Both resolve against seq=0 -- RacingEntityStore
            // (via `gate`) holds both ApplyTransitionSteps after their reads until both have read, so
            // both provably observed that same seq before either can write, regardless of which
            // StartWorkflow call the host schedules first.
            var instanceAId = await host.StartWorkflow(TransitionWorkflow.Id, StateEventInput.Seed("f1", "build.succeeded", by: "user:a"));
            var instanceBId = await host.StartWorkflow(TransitionWorkflow.Id, StateEventInput.Seed("f1", "build.failed", by: "user:b"));

            var instanceA = await Poll.UntilComplete(persistence, instanceAId, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
            var instanceB = await Poll.UntilComplete(persistence, instanceBId, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));

            // The race must actually have been forced. If a party gave up waiting at the barrier the
            // two instances never held the same pre-write seq, and every assertion below is then
            // measuring something other than the fence -- so say THAT, rather than leaving a reader
            // with an unexplained pair of workflow statuses.
            gate.TimedOut.Should().BeFalse(
                "the two-party barrier must rendezvous for this test to exercise the seq fence at all; "
                + "a timed-out barrier means only one instance ever reached Load, so no race was forced");

            // Exactly one instance actually wrote (Complete, having run ApplyTransition AND
            // EnterState); the other's ApplyTransitionStep hit the stale-seq fence
            // (ConcurrencyException) and, per Task 10's ErrorBehavior=Terminate, ended
            // Terminated -- it dropped cleanly rather than corrupting the row or retrying forever.
            var statuses = new[] { instanceA.Status, instanceB.Status };
            statuses.Should().Contain(WorkflowStatus.Complete);
            statuses.Should().Contain(WorkflowStatus.Terminated);
            statuses.Count(s => s == WorkflowStatus.Complete).Should().Be(1);
            statuses.Count(s => s == WorkflowStatus.Terminated).Should().Be(1);

            using var finalScope = provider.CreateScope();
            var finalStore = finalScope.ServiceProvider.GetRequiredService<IEntityStore>();
            var entity = finalStore.Load("f1");
            var log = finalStore.Log("f1");

            entity.Should().NotBeNull();

            // The core assertions: exactly ONE write landed (seq advanced by exactly one hop -- NEVER
            // seq==2, which two blind concurrent writes would have produced), exactly ONE log entry
            // for the winner (no lost update, no duplicate), and the persisted row's state matches
            // that single logged hop exactly (no torn/corrupt row straddling two transitions).
            entity!.Seq.Should().Be(1);
            log.Should().HaveCount(1);
            log[0].From.Should().Be("build");
            log[0].To.Should().Be(entity.State);
            entity.State.Should().BeOneOf("test", "build");

            // The winner is internally consistent with whichever event actually landed.
            if (entity.State == "test")
            {
                log[0].Event.Should().Be("build.succeeded");
                log[0].By.Should().Be("user:a");
                entity.Status.Should().Be(EntityStatus.InProgress);
            }
            else
            {
                log[0].Event.Should().Be("build.failed");
                log[0].By.Should().Be("user:b");
                entity.Status.Should().Be(EntityStatus.InProgress);
            }
        }
        finally
        {
            host.Stop();
        }
    }
}

public class PostgresConcurrentEventsSerializeTests : ConcurrentEventsSerializeTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresConcurrentEventsSerializeTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

public class MongoConcurrentEventsSerializeTests : ConcurrentEventsSerializeTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoConcurrentEventsSerializeTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
