using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Locking.Postgres;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 6 of the activity-spine slice A (2026-08-22) -- the proof: <see cref="ActivitySweep"/> is the
/// DURABLE source of truth, not merely a backstop that happens to also work. The host built here
/// deliberately has NO <see cref="ActivityLifecycleSubscriber"/> wired at all -- modeling "the pod that
/// was going to dispatch this completion is down" -- so the only thing that can ever move the entity
/// forward is <see cref="ActivitySweep.SweepOnce"/> finding the completed <c>build-wf</c> instance via
/// <see cref="IPersistenceProvider.GetWorkflowInstances"/> and dispatching it through the SAME
/// <see cref="ActivityOutcomeDispatcher"/>/epoch-gate path the live subscriber would have used.
/// </summary>
public class ActivitySweepRecoveryTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public ActivitySweepRecoveryTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>
    /// Mirrors <c>FeatureOnRealActivitiesTests.BuildHost</c> (the real launcher, the real distributed
    /// lock, the real dispatcher) with two deliberate differences: NO <see cref="ActivityLifecycleSubscriber"/>
    /// is registered at all (there is nothing to "forget to Subscribe" -- the fast path does not exist
    /// in this host), and <see cref="ActivitySweep"/> is registered as the singleton it would be in
    /// production.
    /// </summary>
    private static ServiceProvider BuildHost(
        string connectionString, StatechartDefinition def, IPathBinder binder,
        IReadOnlyDictionary<string, Type> stepTypes)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>(stepTypes)));
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<StepErrorPolicyEnforcer>();
        foreach (var stepType in stepTypes.Values)
        {
            services.AddTransient(stepType);
        }

        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);

        services.AddSingleton<IActivityLauncher, WorkflowActivityLauncher>();

        services.AddPostgresLocking(connectionString);
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        // This task's deliverable -- registered singleton, exactly like production would.
        services.AddSingleton<ActivityOutcomeDispatcher>();
        services.AddSingleton<ActivitySweep>();

        // The footgun: every hand-built, DI-dependent step type TransitionWorkflow references MUST be
        // registered explicitly, or workflow-core silently stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Local bounded-poll helper over <see cref="IPersistenceProvider.GetWorkflowInstances"/>,
    /// mirroring <c>WorkflowActivityLauncherTests.PollForInstance</c>.</summary>
    private static async Task<WorkflowInstance?> PollForInstance(
        IPersistenceProvider persistence, Func<WorkflowInstance, bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var instances = await persistence.GetWorkflowInstances(null, null, null, null, 0, 100);
            var match = instances.FirstOrDefault(predicate);
            if (match is not null)
            {
                return match;
            }
            await Task.Delay(100);
        }
        return null;
    }

    private static EntityInstance? Load(ServiceProvider provider, string id)
    {
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        return store.Load(id);
    }

    private static async Task<EntityInstance> PollUntil(
        ServiceProvider provider, string id, Func<EntityInstance, bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        EntityInstance? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = Load(provider, id);
            if (last is not null && predicate(last))
            {
                return last;
            }
            await Task.Delay(100);
        }
        throw new InvalidOperationException(
            $"Entity '{id}' never satisfied the predicate within {timeout}. Last observed: " +
            $"State={last?.State}, Seq={last?.Seq}.");
    }

    [Fact]
    public async Task Sweep_dispatches_a_completion_the_dropped_fast_path_never_would_have()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var statechartLoader = new StatechartLoader();
        var def = statechartLoader.Load(File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json")));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(connectionString, def, binder, new Dictionary<string, Type>
        {
            ["emit-outcome"] = typeof(EmitOutcomeStep),
        });

        using (var schemaScope = provider.CreateScope())
        {
            var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
            await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loaderSvc = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var launcher = provider.GetRequiredService<IActivityLauncher>();
        var sweep = provider.GetRequiredService<ActivitySweep>();

        // "build"'s activity, and "test"'s (build.succeeded routes high-risk features to "test" --
        // see feature.statechart.json) so the sweep's dispatch has a real target state to enter.
        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "build-wf.json"))));
        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "test-wf.json"))));
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        // Deliberately NOT registering ActivityLifecycleSubscriber, let alone calling Subscribe() --
        // there is no fast path in this host at all (see BuildHost's remarks).

        host.Start();
        try
        {
            // Seed the entity directly IN "build" at a non-trivial launch epoch (Seq=5), as if a prior
            // (unmodeled) transition already entered "build" and launched its activity -- exactly the
            // state EnterStateStep would have left it in.
            const long launchEpoch = 5;
            var entity = new EntityInstance
            {
                Id = "f1",
                EntityType = "feature",
                DefinitionId = "test-def",
                DefinitionVersion = 1,
                State = "build",
                Status = EntityStatus.InProgress,
                Data = new JObject { ["title"] = "SSO login", ["riskLevel"] = "high" },
                Seq = launchEpoch,
            };
            using (var seedScope = provider.CreateScope())
            {
                seedScope.ServiceProvider.GetRequiredService<IEntityStore>().Create(entity);
            }

            // Launch build-wf for that entity -- referenced by (entityId, launchEpoch) per
            // ActivityConventions.BuildReference, exactly as EnterStateStep would have.
            await launcher.Launch("build-wf", entity);

            var completed = await PollForInstance(
                persistence,
                r => r.WorkflowDefinitionId == "build-wf" && r.Reference == $"activity:f1:{launchEpoch}"
                     && r.Status == WorkflowStatus.Complete,
                TestTimeouts.ToFinish(TimeSpan.FromSeconds(15)));
            completed.Should().NotBeNull("build-wf must run to completion even with no subscriber attached");

            // DROPPED: nothing dispatched the completion -- the entity is still exactly where it was.
            var beforeSweep = Load(provider, "f1");
            beforeSweep.Should().NotBeNull();
            beforeSweep!.State.Should().Be("build");
            beforeSweep.Seq.Should().Be(launchEpoch);

            await sweep.SweepOnce();

            // The sweep found the completed activity, confirmed the entity is still at the launch
            // epoch (idempotency check), and dispatched build.succeeded through the same epoch-armed
            // path the live subscriber would have used -- moving the entity out of "build" exactly once.
            var after = await PollUntil(provider, "f1", e => e.State != "build", TestTimeouts.ToFinish(TimeSpan.FromSeconds(15)));
            after.State.Should().Be("test", "riskLevel=high routes build.succeeded to 'test'");
            after.Seq.Should().Be(launchEpoch + 1);
            after.Status.Should().Be(EntityStatus.InProgress);

            using (var logScope = provider.CreateScope())
            {
                var log = logScope.ServiceProvider.GetRequiredService<IEntityStore>().Log("f1");
                log.Should().ContainSingle(r =>
                    r.From == "build" && r.Event == "build.succeeded" && r.To == "test");
            }
        }
        finally
        {
            host.Stop();
        }
    }

    /// <summary>
    /// The FAILURE-recovery mirror of <see cref="Sweep_dispatches_a_completion_the_dropped_fast_path_never_would_have"/>:
    /// same "no <see cref="ActivityLifecycleSubscriber"/> at all" host, but the activity instance settles
    /// <see cref="WorkflowStatus.Terminated"/> (per <c>FeatureOnRealActivitiesTests</c>'s
    /// <c>failing.statechart.json</c>/<c>fail-wf.json</c>/<see cref="ThrowingStep"/> fixtures, whose
    /// <c>onError.behavior: terminate</c> requires <see cref="StepErrorPolicyEnforcer"/> wired onto
    /// <c>host.OnStepError</c> to actually terminate the instance) instead of Complete. Proves
    /// <see cref="ActivitySweep"/>'s OTHER branch -- <c>ReconcileTerminal(WorkflowStatus.Terminated)</c>
    /// calling <see cref="ActivityOutcomeDispatcher.DispatchFailure"/> -- is the durable source of truth
    /// for a dropped failure, not merely for a dropped completion.
    /// </summary>
    [Fact]
    public async Task Sweep_dispatches_a_failure_the_dropped_fast_path_never_would_have()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var statechartLoader = new StatechartLoader();
        var def = statechartLoader.Load(File.ReadAllText(Path.Combine("fixtures", "failing.statechart.json")));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(connectionString, def, binder, new Dictionary<string, Type>
        {
            ["throw"] = typeof(ThrowingStep),
        });

        using (var schemaScope = provider.CreateScope())
        {
            var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
            await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loaderSvc = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var launcher = provider.GetRequiredService<IActivityLauncher>();
        var sweep = provider.GetRequiredService<ActivitySweep>();
        var enforcer = provider.GetRequiredService<StepErrorPolicyEnforcer>();

        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "fail-wf.json"))));
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        // Required for fail-wf's step to actually terminate (onError.behavior: terminate) -- without
        // this, native workflow-core error handling never reaches WorkflowStatus.Terminated.
        host.OnStepError += enforcer.Handle;

        // Deliberately NOT registering ActivityLifecycleSubscriber, let alone calling Subscribe() --
        // there is no fast path in this host at all (see BuildHost's remarks).

        host.Start();
        try
        {
            // Seed the entity directly IN "working" at a non-trivial launch epoch (Seq=5), as if a
            // prior (unmodeled) transition already entered "working" and launched its activity --
            // exactly the state EnterStateStep would have left it in.
            const long launchEpoch = 5;
            var entity = new EntityInstance
            {
                Id = "w1",
                EntityType = "widget",
                DefinitionId = "test-def",
                DefinitionVersion = 1,
                State = "working",
                Status = EntityStatus.InProgress,
                Data = new JObject(),
                Seq = launchEpoch,
            };
            using (var seedScope = provider.CreateScope())
            {
                seedScope.ServiceProvider.GetRequiredService<IEntityStore>().Create(entity);
            }

            // Launch fail-wf for that entity -- referenced by (entityId, launchEpoch) per
            // ActivityConventions.BuildReference, exactly as EnterStateStep would have.
            await launcher.Launch("fail-wf", entity);

            var terminated = await PollForInstance(
                persistence,
                r => r.WorkflowDefinitionId == "fail-wf" && r.Reference == $"activity:w1:{launchEpoch}"
                     && r.Status == WorkflowStatus.Terminated,
                TestTimeouts.ToFinish(TimeSpan.FromSeconds(15)));
            terminated.Should().NotBeNull("fail-wf must terminate (onError.behavior: terminate) even with no subscriber attached");

            // DROPPED: nothing dispatched the failure -- the entity is still exactly where it was, and
            // still InProgress (proving the fast path really is absent).
            var beforeSweep = Load(provider, "w1");
            beforeSweep.Should().NotBeNull();
            beforeSweep!.State.Should().Be("working");
            beforeSweep.Seq.Should().Be(launchEpoch);
            beforeSweep.Status.Should().Be(EntityStatus.InProgress);

            await sweep.SweepOnce();

            // The sweep found the terminated activity, confirmed the entity is still at the launch
            // epoch (idempotency check), and dispatched activity.failed through the same epoch-armed
            // path the live subscriber would have used -- "working" has no domain transition for it,
            // so Task 4's Failed-mark path applies: state unchanged, Status -> Failed.
            var after = await PollUntil(provider, "w1", e => e.Status == EntityStatus.Failed, TestTimeouts.ToFinish(TimeSpan.FromSeconds(15)));
            after.State.Should().Be("working");
            after.Seq.Should().Be(launchEpoch + 1);

            using (var logScope = provider.CreateScope())
            {
                var log = logScope.ServiceProvider.GetRequiredService<IEntityStore>().Log("w1");
                log.Should().ContainSingle(r =>
                    r.From == "working" && r.Event == "activity.failed" && r.To == "working");
            }
        }
        finally
        {
            host.Stop();
        }
    }
}
