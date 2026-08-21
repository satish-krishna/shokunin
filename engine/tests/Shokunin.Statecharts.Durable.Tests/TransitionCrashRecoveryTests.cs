using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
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
/// </remarks>
public class TransitionCrashRecoveryTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public TransitionCrashRecoveryTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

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
      "steps": [
        { "id": "wait", "stepType": "noop", "waitFor": { "event": "activity.launched", "key": "f1" }, "outputPath": "$.observed" }
      ]
    }
    """;

    public sealed class NoopMarkerStep : SchemaStep<JObject, object>
    {
        protected override Task<object> Execute(JObject input, IStepExecutionContext ctx) => Task.FromResult<object>(new object());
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
        string connectionString, StatechartDefinition def, IPathBinder binder, Action<IServiceCollection> registerLauncher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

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

        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        registerLauncher(services);

        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Opens a standalone <see cref="EfEntityStore"/> against the SAME (already-migrated)
    /// database, independent of any host's DI container -- used to inspect persisted state between
    /// host1's teardown and host2's startup, when no provider is alive.</summary>
    private static EfEntityStore OpenStandaloneStore(string connectionString)
    {
        var options = new DbContextOptionsBuilder<StatechartDbContext>().UseNpgsql(connectionString).Options;
        return new EfEntityStore(new StatechartDbContext(options));
    }

    [Fact]
    public async Task Transition_recovers_without_double_apply_or_dropped_activity_after_a_host_restart_mid_transition()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var loader = new StatechartLoader();
        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var def = loader.Load(json);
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
            connectionString, def, binder, s => s.AddSingleton<IActivityLauncher, BlockingActivityLauncher>());

        using (var schemaScope = provider1.CreateScope())
        {
            var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
            db.Database.EnsureCreated();
        }

        using (var seedScope = provider1.CreateScope())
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

        var host1 = provider1.GetRequiredService<IWorkflowHost>();
        var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
        var enforcer1 = provider1.GetRequiredService<StepErrorPolicyEnforcer>();
        var blockingLauncher = (BlockingActivityLauncher)provider1.GetRequiredService<IActivityLauncher>();

        registry1.RegisterWorkflow(TransitionWorkflow.Build());

        host1.OnStepError += enforcer1.Handle;
        host1.Start();

        await host1.StartWorkflow(TransitionWorkflow.Id, new StateEventInput
        {
            EntityId = "f1",
            Type = "prd.approved",
            By = "user:pm",
        });

        // Pin the crash point: wait until EnterStateStep has actually entered Launch (proof
        // ApplyTransitionStep already finished as its own pointer) but has NOT yet published anything
        // (BlockingActivityLauncher blocks before that would happen). host1 is abandoned right here --
        // see the remarks above for why no Stop()/Dispose() follows.
        await blockingLauncher.LaunchEntered.WaitAsync(TimeSpan.FromSeconds(20));

        // --- Between hosts: prove the atomic write+log already landed exactly once, with NO host
        // alive at all -- SaveWithLog is a direct EF commit independent of workflow-core's own pointer
        // persistence, so this must already be true before any recovery happens. ---
        {
            var standaloneStore = OpenStandaloneStore(connectionString);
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
            connectionString, def, binder, s => s.AddSingleton<IActivityLauncher, ScriptedActivityLauncher>());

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
            var observerId = await host2.StartWorkflow("activity-launch-observer", new JObject());

            // The activity is launched exactly once on recovery -- observed via the scripted
            // launcher's published outcome landing on the parked observer, not an internal counter.
            var observed = await Poll.UntilComplete(persistence2, observerId, TimeSpan.FromSeconds(20));
            observed.Status.Should().Be(WorkflowStatus.Complete);
            ((JObject)observed.Data)["observed"]!["activityId"]!.Value<string>().Should().Be("build-wf");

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
}
