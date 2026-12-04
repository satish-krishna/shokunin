using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 8 of the statechart-durability plan -- the ADR-0015 crash-recovery gate: "a transition
/// workflow that crashes between writing the new state and launching its activity recovers without
/// double-applying the transition or dropping the activity." Exploits the split-step
/// (<see cref="ApplyTransitionStep"/> completes as its own pointer; <see cref="EnterStateStep"/> is
/// the side-effecting pointer, ADR-0014) with a genuine two-host restart on Postgres.
/// </summary>
/// <remarks>
/// <para>
/// <b>Landing the crash deterministically.</b> <see cref="BlockingActivityLauncher"/> signals
/// <see cref="BlockingActivityLauncher.LaunchEntered"/> the instant <see cref="EnterStateStep"/> calls
/// <c>Launch</c>, then blocks FOREVER -- it never publishes anything. host1 starts the transition and
/// awaits that signal (proof <see cref="ApplyTransitionStep"/> already completed as its own pointer
/// AND <see cref="EnterStateStep"/> has begun running but has not yet made the launch observable) --
/// pinning the crash strictly between the write landing and the activity becoming observable, the
/// exact window the ADR-0015 gate targets. host1 is then simply ABANDONED (no <c>Stop()</c>, no
/// <c>Dispose()</c>): a spike proved <c>IWorkflowHost.Stop()</c> blocks forever when a step's Task is
/// genuinely still in flight (the executor's worker thread is parked on the never-completing gate and
/// can never reach the point where it would notice a stop signal) -- which is not a bug to route
/// around, but the faithful shape of what is being simulated, since a real process crash does not wait
/// for a graceful shutdown either. See the test method's own comment for the full reasoning on why
/// leaving host1's background poll loop running is harmless here.
/// </para>
/// <para>
/// <b>Why polling on entity.State is enough now.</b> Task 8 also closed the two-separate-commits
/// defect in <c>ApplyTransitionStep</c> (<see cref="IEntityStore.SaveWithLog"/> replaces the old
/// <c>Save</c>+<c>AppendLog</c> pair): the entity write and its transition-log append are now ONE
/// atomic commit, so there is no narrow window where only one of the two is visible (contrast
/// <c>DurableTransitionTests</c>' polling loop comment, written before this fix).
/// </para>
/// <para>
/// <b>host2 recovery is fully automatic.</b> Mirrors <c>HostReentrancyOnPostgresTests</c>' restart
/// pattern: host2 is a FRESH DI container/host on the SAME Postgres database. The test parks the
/// activity-launch observer FIRST (before anything else), then calls nothing further -- host2's own
/// poll loop discovers the stalled instance (its <c>EnterState</c> pointer never completed) and
/// re-runs <see cref="EnterStateStep"/> on its own, this time against a <see cref="ScriptedActivityLauncher"/>
/// that actually publishes. If the split-step boundary were wrong and <see cref="ApplyTransitionStep"/>
/// re-ran too, the entity would show <c>seq == 2</c>/two log entries (double-apply) instead of the
/// single hop asserted below.
/// </para>
/// <para>
/// <b>Task 5 of Plan 3 (statechart-plan3-per-entity-lock).</b> <c>StatechartDispatcher.Dispatch</c>
/// no longer fire-and-forgets <c>StartWorkflow</c> -- it acquires a per-entity <see cref="IEntityLock"/>
/// and runs the transition SYNCHRONOUSLY to completion on the calling thread via
/// <c>ISyncWorkflowRunner.RunWorkflowSync<object>(persistSate: true)</c> (Plan 3 Tasks 2-4). This gate
/// re-proves the SAME crash-recovery guarantee through that new path:
/// <see cref="Dispatch_driven_transition_recovers_without_double_apply_or_dropped_activity_after_a_host_restart_mid_transition"/>
/// drives the crash-forcing transition through <c>dispatcher.Dispatch</c> (called un-awaited, since
/// it now blocks the calling thread) instead of <c>host.StartWorkflow</c>, using the exact same
/// <see cref="BlockingActivityLauncher"/>/abandon-host1/fresh-host2 technique documented above. host1
/// uses <see cref="InMemoryEntityLock"/>, not the real Redis lock: the lock's job here is only to let
/// <c>Dispatch</c> construct at all (it is a required dependency), never contention -- there is no
/// second dispatch racing this one -- and an in-process lock means host1's held lease simply vanishes
/// with the abandoned process, with no Redis TTL (30s) for host2 to wait out before it could do
/// anything that needed the lock. host2 needs no lock or dispatcher at all: recovery here, exactly as
/// in the original case, is workflow-core's OWN poll loop resuming the persisted, stalled
/// <c>EnterState</c> pointer -- never a second call through <c>Dispatch</c>.
/// </para>
/// </remarks>
public abstract class TransitionCrashRecoveryTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    // ------------------------------------------------------------------------------------------
    // The activity-launch observer -- identical shape to DurableTransitionTests' own copy (this
    // project's established duplication convention: HostReentrancyOnPostgresTests, DurableTransitionTests,
    // and this class each keep their own small NoopMarkerStep/observer JSON rather than sharing a
    // cross-file public type).
    // ------------------------------------------------------------------------------------------

    private const string ActivityLaunchObserverJson = """
    {
      "id": "activity-launch-observer",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "wait", "stepType": "noop", "waitFor": { "event": "activity.launched", "key": "f1" }, "outputPath": "$.observed" }
      ]
    }
    """;

    public sealed class NoopMarkerStep : SchemaStep<JsonObject, object>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("NoopMarkerStep", "Test step NoopMarkerStep.", "Test");

        protected override Task<object> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult<object>(new object());
    }

    // ------------------------------------------------------------------------------------------
    // The crash-forcing test double: signals the instant it is entered, then blocks forever --
    // never calls IWorkflowHost.PublishEvent, so the activity launch never becomes observable on
    // host1's run. No IWorkflowHost dependency is needed at all (contrast ScriptedActivityLauncher).
    // ------------------------------------------------------------------------------------------

    private sealed class BlockingActivityLauncher : IActivityLauncher
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes the instant <see cref="Launch"/> is entered -- the test's signal that
        /// <see cref="ApplyTransitionStep"/> already finished (its own, separate pointer) and
        /// <see cref="EnterStateStep"/> has now started running.</summary>
        public Task LaunchEntered => _entered.Task;

        public Task Launch(string activityId, EntityInstance entity)
        {
            _entered.TrySetResult();
            return _release.Task;   // never completes in this test -- host1 is stopped first
        }
    }

    // ------------------------------------------------------------------------------------------
    // Host construction -- mirrors DurableTransitionTests.BuildHost, parameterized on the launcher
    // registration so host1 (BlockingActivityLauncher) and host2 (ScriptedActivityLauncher) can share
    // one builder.
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(
        IStatechartBackend backend, string json, IPathBinder binder, Action<IServiceCollection> registerLauncher,
        bool wireDispatcher = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        backend.AddPersistence(services, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["noop"] = typeof(NoopMarkerStep),
        }));
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<StepErrorPolicyEnforcer>();
        services.AddTransient<NoopMarkerStep>();

        services.AddSingleton(TestCatalog.Over(json));
        services.AddSingleton(binder);
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        registerLauncher(services);

        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // Task 5 (Plan 3): the dispatcher-driven crash case drives the transition through
        // StatechartDispatcher.Dispatch, which now requires an IEntityLock and runs synchronously via
        // ISyncWorkflowRunner. See this class's remarks for why InMemoryEntityLock (not the real Redis
        // lock) is the right choice here -- contention is not what this test is about.
        if (wireDispatcher)
        {
            services.AddSingleton<IEntityLock, InMemoryEntityLock>();
            services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();
        }

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Transition_recovers_without_double_apply_or_dropped_activity_after_a_host_restart_mid_transition()
    {
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        // --- host1: start the transition, let it complete ApplyTransitionStep (its own pointer,
        // atomic write+log), then crash it strictly inside EnterStateStep's activity launch -- before
        // that launch becomes observable.
        //
        // DELIBERATELY NOT wrapped in `using`, and host1.Stop() is DELIBERATELY never called: a
        // spike proved IWorkflowHost.Stop() (and, transitively, disposing its ServiceProvider) BLOCKS
        // FOREVER when a step's Task is genuinely still in flight -- the executor's worker thread is
        // parked awaiting BlockingActivityLauncher's never-completing gate and can never reach the
        // point where it would notice a stop signal. That is not a test bug to work around; it is the
        // actual, faithful shape of a process crash -- a real process death does not wait for a
        // graceful Stop() either. host1/provider1 are simply abandoned here. Their background poll
        // loop keeps running against THIS TEST'S OWN isolated database for the rest of the process,
        // which is harmless: BlockingActivityLauncher touches no store/host state (it only awaits an
        // in-memory gate), workflow-core does not re-dispatch a pointer that is already mid-flight in
        // the same host, and the isolated per-test database means it cannot race any other test. ---
        var provider1 = BuildHost(
            backend, json, binder, s => s.AddSingleton<IActivityLauncher, BlockingActivityLauncher>());

        await backend.InitializeSchema(provider1);

        using (var seedScope = provider1.CreateScope())
        {
            var store = seedScope.ServiceProvider.GetRequiredService<IEntityStore>();
            store.Create(new EntityInstance
            {
                Id = "f1",
                EntityType = "feature",
                DefinitionId = "test-def",
                DefinitionVersion = 1,
                State = "plan",
                Status = EntityStatus.WaitingOnHuman,
                Data = new JsonObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 0,
                CreatedUtc = DateTime.UtcNow,
            });
        }

        var host1 = provider1.GetRequiredService<IWorkflowHost>();
        var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
        var enforcer1 = provider1.GetRequiredService<StepErrorPolicyEnforcer>();
        var blockingLauncher = (BlockingActivityLauncher)provider1.GetRequiredService<IActivityLauncher>();

        registry1.RegisterWorkflow(TransitionWorkflow.Build());

        host1.OnStepError += enforcer1.Handle;
        host1.Start();

        await host1.StartWorkflow(TransitionWorkflow.Id, StateEventInput.Seed("f1", "prd.approved", by: "user:pm"));

        // Pin the crash point: wait until EnterStateStep has actually entered Launch (proof
        // ApplyTransitionStep already finished as its own pointer) but has NOT yet published anything
        // (BlockingActivityLauncher blocks before that would happen). Silence host1's pollers and
        // non-blocked consumers right here so the "crashed" host cannot keep polling the shared
        // database and stealing ScheduledCommands or observer events from host2 (issues #52, #60).
        await blockingLauncher.LaunchEntered.WaitAsync(TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
        SilenceAbandonedHost(provider1);

        // --- Between hosts: prove the atomic write+log already landed exactly once, with NO host
        // alive at all -- SaveWithLog is a direct EF commit independent of workflow-core's own pointer
        // persistence, so this must already be true before any recovery happens. ---
        {
            var standaloneStore = backend.OpenStandaloneStore();
            var afterCrash = standaloneStore.Load("f1");
            var logAfterCrash = standaloneStore.Log("f1");

            afterCrash.Should().NotBeNull();
            afterCrash!.State.Should().Be("build");
            afterCrash.Seq.Should().Be(1);
            logAfterCrash.Should().ContainSingle(r =>
                r.From == "plan" && r.Event == "prd.approved" && r.To == "build" && r.By == "user:pm");
        }

        // --- host2: a FRESH host/DI-container on the SAME Postgres database, with a launcher that
        // actually publishes. The test calls NEITHER StartWorkflow for the transition NOR anything
        // else that would drive recovery -- host2's own poll loop must discover and re-run the
        // stalled EnterState pointer entirely on its own. ---
        using var provider2 = BuildHost(
            backend, json, binder, s => s.AddSingleton<IActivityLauncher, ScriptedActivityLauncher>());

        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        var loaderSvc2 = provider2.GetRequiredService<ShokuninDefinitionLoader>();
        var enforcer2 = provider2.GetRequiredService<StepErrorPolicyEnforcer>();

        registry2.RegisterWorkflow(loaderSvc2.Load(ActivityLaunchObserverJson));
        registry2.RegisterWorkflow(TransitionWorkflow.Build());

        host2.OnStepError += enforcer2.Handle;
        host2.Start();
        try
        {
            // Park the observer FIRST, before host2's poll loop has any chance to resume the stalled
            // instance and publish -- mirrors DurableTransitionTests/HostReentrancyOnPostgresTests'
            // "park the listener before the thing that publishes runs" ordering.
            var observerId = await host2.StartWorkflow("activity-launch-observer", new JsonObject());

            // The activity is launched exactly once on recovery -- observed via the scripted
            // launcher's published outcome landing on the parked observer, not an internal counter.
            var observed = await Poll.UntilComplete(persistence2, observerId, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
            observed.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)observed.Data)["observed"]!["activityId"]!.GetValue<string>().Should().Be("build-wf");

            // The entity is in the target state EXACTLY ONCE: seq advanced by exactly one hop, ONE
            // log entry for the hop -- no double-apply from ApplyTransitionStep re-running, no lost
            // log entry (already proven between-hosts above; re-asserted here to prove recovery did
            // not disturb it either).
            using var pollScope = provider2.CreateScope();
            var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
            var loaded = store.Load("f1");
            var log = store.Log("f1");

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("build");
            loaded.Status.Should().Be(EntityStatus.InProgress);
            loaded.Seq.Should().Be(1);

            log.Should().ContainSingle(r =>
                r.From == "plan" && r.Event == "prd.approved" && r.To == "build" && r.By == "user:pm");
        }
        finally
        {
            host2.Stop();
        }
    }

    /// <summary>
    /// Task 5 of Plan 3 (statechart-plan3-per-entity-lock) -- re-proves the SAME crash-recovery
    /// guarantee as the test above, but through <see cref="StatechartDispatcher.Dispatch"/> (the
    /// dispatcher now runs the transition SYNCHRONOUSLY, under a per-entity <see cref="IEntityLock"/>,
    /// via <c>ISyncWorkflowRunner.RunWorkflowSync<object>(persistSate: true)</c>, instead of the old
    /// fire-and-forget <c>host.StartWorkflow</c>). The mid-transition window is landed exactly the
    /// same way: <see cref="BlockingActivityLauncher"/> signals the instant <c>EnterStateStep</c>
    /// calls <c>Launch</c> (proof <c>ApplyTransitionStep</c>'s own pointer already committed) and then
    /// blocks forever, so the synchronous run -- and the <c>Dispatch</c> call driving it -- never
    /// returns. Because <c>Dispatch</c> now blocks the calling thread for the run's whole duration,
    /// it is invoked WITHOUT awaiting (a detached call, exactly like <c>DoubleLaunchSerializeTests</c>'
    /// and <c>StaleEnterStateReadTests</c>' own un-awaited dispatches) so the test thread is free to
    /// wait on the launcher's signal instead. host1 is then silenced/abandoned exactly as before --
    /// its in-flight <c>Dispatch</c> Task never awaited or observed again -- and host2
    /// is a fresh host/DI container on the SAME Postgres database, with NO dispatcher or lock at all:
    /// recovery is workflow-core's own poll loop resuming the persisted, stalled <c>EnterState</c>
    /// pointer, not a second <c>Dispatch</c> call. See this class's remarks for why host1 uses
    /// <see cref="InMemoryEntityLock"/> rather than the real Redis lock.
    /// </summary>
    [Fact]
    public async Task Dispatch_driven_transition_recovers_without_double_apply_or_dropped_activity_after_a_host_restart_mid_transition()
    {
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        // --- host1: same crash-forcing shape as the test above, but the transition is driven through
        // StatechartDispatcher.Dispatch (wireDispatcher: true) rather than host1.StartWorkflow
        // directly. DELIBERATELY NOT wrapped in `using`; host1.Stop() is DELIBERATELY never called --
        // see the class remarks / the test above for why that is the faithful shape of a process
        // crash, not a bug to route around. ---
        var provider1 = BuildHost(
            backend, json, binder, s => s.AddSingleton<IActivityLauncher, BlockingActivityLauncher>(),
            wireDispatcher: true);

        await backend.InitializeSchema(provider1);

        using (var seedScope = provider1.CreateScope())
        {
            var store = seedScope.ServiceProvider.GetRequiredService<IEntityStore>();
            store.Create(new EntityInstance
            {
                Id = "f1",
                EntityType = "feature",
                DefinitionId = "test-def",
                DefinitionVersion = 1,
                State = "plan",
                Status = EntityStatus.WaitingOnHuman,
                Data = new JsonObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 0,
                CreatedUtc = DateTime.UtcNow,
            });
        }

        var host1 = provider1.GetRequiredService<IWorkflowHost>();
        var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
        var enforcer1 = provider1.GetRequiredService<StepErrorPolicyEnforcer>();
        var dispatcher1 = provider1.GetRequiredService<IStatechartDispatcher>();
        var blockingLauncher = (BlockingActivityLauncher)provider1.GetRequiredService<IActivityLauncher>();

        registry1.RegisterWorkflow(TransitionWorkflow.Build());

        host1.OnStepError += enforcer1.Handle;
        host1.Start();

        // Un-awaited: Dispatch now acquires the per-entity lock and runs the transition to completion
        // SYNCHRONOUSLY on whatever thread calls it -- awaiting here would block the test thread on
        // BlockingActivityLauncher's never-completing gate right along with it. The returned Task is
        // deliberately never awaited or observed again -- it is abandoned along with host1/provider1.
        var d1 = dispatcher1.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

        // Pin the crash point: identical wait to the test above -- EnterStateStep has entered Launch
        // (ApplyTransitionStep's pointer already committed) but has not yet published anything.
        // Silence host1's pollers and consumers right here so it behaves like a genuinely crashed
        // process rather than a live second node stealing ScheduledCommands/events from host2
        // (issues #52, #60).
        await blockingLauncher.LaunchEntered.WaitAsync(TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
        SilenceAbandonedHost(provider1);

        // --- Between hosts: the atomic write+log already landed exactly once, with no host alive at
        // all -- identical check to the test above. ---
        {
            var standaloneStore = backend.OpenStandaloneStore();
            var afterCrash = standaloneStore.Load("f1");
            var logAfterCrash = standaloneStore.Log("f1");

            afterCrash.Should().NotBeNull();
            afterCrash!.State.Should().Be("build");
            afterCrash.Seq.Should().Be(1);
            logAfterCrash.Should().ContainSingle(r =>
                r.From == "plan" && r.Event == "prd.approved" && r.To == "build" && r.By == "user:pm");
        }

        // --- host2: a FRESH host/DI-container on the SAME Postgres database. NO dispatcher, NO lock
        // registered at all -- recovery here is purely workflow-core's own poll loop resuming the
        // stalled EnterState pointer, never a second Dispatch call. ---
        using var provider2 = BuildHost(
            backend, json, binder, s => s.AddSingleton<IActivityLauncher, ScriptedActivityLauncher>());

        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        var loaderSvc2 = provider2.GetRequiredService<ShokuninDefinitionLoader>();
        var enforcer2 = provider2.GetRequiredService<StepErrorPolicyEnforcer>();

        registry2.RegisterWorkflow(loaderSvc2.Load(ActivityLaunchObserverJson));
        registry2.RegisterWorkflow(TransitionWorkflow.Build());

        host2.OnStepError += enforcer2.Handle;
        host2.Start();
        try
        {
            // Park the observer FIRST, before host2's poll loop has any chance to resume the stalled
            // instance and publish.
            var observerId = await host2.StartWorkflow("activity-launch-observer", new JsonObject());

            // The activity is launched exactly once on recovery -- observed via the scripted
            // launcher's published outcome landing on the parked observer, not an internal counter.
            var observed = await Poll.UntilComplete(persistence2, observerId, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
            observed.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)observed.Data)["observed"]!["activityId"]!.GetValue<string>().Should().Be("build-wf");

            // The entity is in the target state EXACTLY ONCE: seq advanced by exactly one hop, ONE
            // log entry for the hop -- no double-apply from ApplyTransitionStep re-running under the
            // NEW dispatcher path, no lost log entry.
            using var pollScope = provider2.CreateScope();
            var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
            var loaded = store.Load("f1");
            var log = store.Log("f1");

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("build");
            loaded.Status.Should().Be(EntityStatus.InProgress);
            loaded.Seq.Should().Be(1);

            log.Should().ContainSingle(r =>
                r.From == "plan" && r.Event == "prd.approved" && r.To == "build" && r.By == "user:pm");
        }
        finally
        {
            host2.Stop();
        }
    }

    /// <summary>
    /// Stops every <see cref="IBackgroundTask"/> on the "crashed" host except <c>WorkflowConsumer</c>
    /// (which would block waiting for the in-flight <see cref="BlockingActivityLauncher"/> step).
    /// Leaving <c>RunnablePoller</c> and <c>EventConsumer</c> alive on the shared database turns the
    /// abandoned host into a competing node without <c>activity-launch-observer</c> registered: it
    /// steals <c>ScheduledCommand</c> rows and claims <c>activity.launched</c> events on behalf of an
    /// observer it cannot execute, stranding the observer in <c>Runnable</c> (issues #52, #60).
    /// </summary>
    private static void SilenceAbandonedHost(IServiceProvider provider)
    {
        var stopped = new HashSet<object>(ReferenceEqualityComparer.Instance);
        // Stop RunnablePoller first so no further database polls or ScheduledCommands are enqueued
        // while the remaining consumers drain.
        var tasks = new List<IBackgroundTask>(provider.GetServices<IBackgroundTask>());
        tasks.Sort((a, b) => string.Equals(a.GetType().Name, "RunnablePoller", StringComparison.Ordinal) ? -1
            : string.Equals(b.GetType().Name, "RunnablePoller", StringComparison.Ordinal) ? 1 : 0);

        foreach (var task in tasks)
        {
            if (task is null || !stopped.Add(task))
            {
                continue;
            }

            if (string.Equals(task.GetType().Name, "WorkflowConsumer", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                task.Stop();
            }
            catch
            {
                // Best-effort silence (e.g. non-idempotent LifeCycleEventPublisher shutdown).
            }
        }
    }
}

public class PostgresTransitionCrashRecoveryTests : TransitionCrashRecoveryTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresTransitionCrashRecoveryTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

public class MongoTransitionCrashRecoveryTests : TransitionCrashRecoveryTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoTransitionCrashRecoveryTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
