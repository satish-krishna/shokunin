using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Locking.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 3 of Plan 3 (statechart-plan3-per-entity-lock) -- the load-bearing gate: carry-forward (a)
/// closed. A per-entity lock now wraps <see cref="StatechartDispatcher.Dispatch"/> and the transition
/// runs synchronously (<see cref="ISyncWorkflowRunner.RunWorkflowSync{TData}"/>) under it, so two
/// concurrent events resolving to the SAME single entry can no longer both run
/// <see cref="EnterStateStep"/> for that entry and double-launch its activity.
/// </summary>
/// <remarks>
/// <para>
/// <b>Isolating the ONE-entry double-launch, not the two-entry legitimate case.</b> Dispatching the
/// SAME event ("build.failed") twice against "build" (a self-loop) would launch the activity twice
/// legitimately -- that is two DIFFERENT entries, not the bug. The bug this test isolates is TWO
/// launches for ONE entry: seed "f1" in "plan" (human-gated, no activity), then dispatch
/// "prd.approved" TWICE, concurrently, as a genuine double-submit. Both resolve the SAME single
/// transition, <c>plan --prd.approved--&gt; build</c> (which has an activity). Without the lock, BOTH
/// <see cref="EnterStateStep"/>s can run (each re-reads the live entity, which by then is "build", and
/// launches the "build" activity) -- the activity launches TWICE for the one entry. With the lock,
/// only one transition actually runs the write; the other blocks on the SAME key, then reloads
/// "build" and finds "prd.approved" unhandled from "build" (<see cref="ApplyTransitionStep"/>'s
/// no-op path) -- so the activity launches exactly ONCE.
/// </para>
/// <para>
/// <b>Forcing contention at the LOCK, not at Load.</b> <c>ConcurrentEventsSerializeTests</c>'
/// <c>RacingGate</c> holds the first two <c>Load</c> calls on a two-party <c>Barrier</c> -- that
/// shape DEADLOCKS once the lock serializes at <c>Dispatch</c>, because only one transition ever
/// reaches <c>Load</c> at a time (the barrier's second party never arrives). This test forces
/// contention differently: it dispatches both events concurrently (two un-awaited
/// <c>dispatcher.Dispatch</c> calls, joined with <c>Task.WhenAll</c>) and lets the REAL distributed
/// lock (the backend's own distributed-lock registration --
/// Task 8 of the distributed-lock-adoption plan swapped this substrate in for Redis) do the
/// serializing -- the lock IS the thing under test, so no artificial rendezvous at <c>Load</c> is
/// needed.
/// </para>
/// <para>
/// <b>Observing the launch count durably, not via an internal counter.</b>
/// <see cref="MarkerActivityLauncher"/> appends one <see cref="TransitionRecord"/> marker to the
/// SAME durable transition log per <c>Launch</c> call (a fresh DI scope's <see cref="IEntityStore"/>
/// per call, mirroring every other step in this engine), keyed by a sentinel <c>Event</c> value
/// (<see cref="LaunchMarkerPrefix"/> + activity id) that can never collide with a real transition's
/// event name. Counting rows in the persisted log is this repo's "assert observable behavior, not
/// internal counters" rule applied to a launch count.
/// </para>
/// </remarks>
public abstract class DoubleLaunchSerializeTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    public const string LaunchMarkerPrefix = "activity.launched:";

    /// <summary>
    /// On each <c>Launch</c>, appends a durable marker record to the transition log through a fresh
    /// DI scope (<see cref="IEntityStore"/> is Scoped, never captured) -- a countable, persisted row,
    /// not an in-memory counter. <c>Seq</c>/<c>From</c>/<c>To</c> are filler (this is not a real
    /// transition); only <c>Event</c> (the sentinel-prefixed activity id) and <c>EntityId</c> matter
    /// to this test's assertion.
    /// </summary>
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

    private static ServiceProvider BuildHost(
        IStatechartBackend backend, string json, IPathBinder binder)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        backend.AddPersistence(services, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(TestCatalog.Over(json));
        services.AddSingleton(binder);
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IActivityLauncher, MarkerActivityLauncher>();

        // The real, distributed lock -- this is the lock-behavior test (per Task 3's ruling), not an
        // incidental dispatcher test, so it uses the backend's real distributed lock
        // connection directly (Task 8: swapped in for Redis), never the in-process InMemoryEntityLock
        // double.
        backend.AddLocking(services);
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        // The footgun (Task 4 of the durability plan): every hand-built, DI-dependent step type
        // TransitionWorkflow references MUST be registered explicitly, or workflow-core silently
        // stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // ValidateScopes: true -- proves IEntityStore is resolved through a fresh scope inside each
        // step and inside the dispatcher (not captured as a singleton).
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Two_concurrent_events_into_one_entry_launch_the_activity_exactly_once()
    {
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(backend, json, binder);

        await backend.InitializeSchema(provider);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

        registry.RegisterWorkflow(TransitionWorkflow.Build());

        host.Start();
        try
        {
            // Seed in "plan" (human-gated, no activity) -- Create() is a single unraced write.
            await dispatcher.Create("f1", TestCatalog.DefinitionId, TestCatalog.Version, new JsonObject { ["title"] = "Some feature", ["riskLevel"] = "high" });

            // The double-submit: TWO concurrent "prd.approved" dispatches resolving the SAME single
            // plan->build entry. Un-awaited on purpose -- this is what forces genuine contention at
            // Dispatch's lock (see this class's remarks on why a Load-gating rendezvous is wrong
            // here).
            var d1 = dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:a"));
            var d2 = dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:b"));
            await Task.WhenAll(d1, d2);

            // Settle: under the NEW (sync-run) Dispatch this is already true the instant WhenAll
            // returns; kept as a bounded poll so this test's RED cycle (against the OLD
            // fire-and-forget Dispatch, which enqueues and returns before the workflow actually
            // runs) observes the eventual settled state rather than a premature snapshot.
            EntityInstance? entity = null;
            System.Collections.Generic.IReadOnlyList<TransitionRecord> log = Array.Empty<TransitionRecord>();
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(20));
            while (DateTime.UtcNow < deadline)
            {
                using var pollScope = provider.CreateScope();
                var pollStore = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
                entity = pollStore.Load("f1");
                log = pollStore.Log("f1");
                if (entity is { State: "build" } && log.Any(r => r.Event == "prd.approved")) break;
                await Task.Delay(200);
            }

            // A settle buffer past the point both dispatches have long since finished: gives a
            // duplicate, late-landing second launch (the very bug under test) every chance to appear
            // before the final read below.
            await Task.Delay(TimeSpan.FromSeconds(1));

            using var finalScope = provider.CreateScope();
            var store = finalScope.ServiceProvider.GetRequiredService<IEntityStore>();
            entity = store.Load("f1");
            log = store.Log("f1");

            entity.Should().NotBeNull();
            entity!.State.Should().Be("build");
            entity.Seq.Should().Be(1); // exactly one write landed -- never seq==2

            // Exactly one logged plan->build hop -- the seq fence lets one write land, the other's
            // duplicate "prd.approved" resolves to nothing from "build" and never even attempts one.
            var realHops = log.Where(r => r.Event == "prd.approved").ToArray();
            realHops.Should().ContainSingle();
            realHops[0].From.Should().Be("plan");
            realHops[0].To.Should().Be("build");

            // THE double-launch assertion: exactly ONE durable launch marker for this single entry.
            var launchMarkers = log.Where(r => r.Event == $"{LaunchMarkerPrefix}build-wf").ToArray();
            launchMarkers.Should().ContainSingle(
                "the single logged plan-prd.approved->build entry must launch the build activity exactly once, " +
                "not once per racing dispatch");
        }
        finally
        {
            host.Stop();
        }
    }
}

public class PostgresDoubleLaunchSerializeTests : DoubleLaunchSerializeTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresDoubleLaunchSerializeTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

public class MongoDoubleLaunchSerializeTests : DoubleLaunchSerializeTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoDoubleLaunchSerializeTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
