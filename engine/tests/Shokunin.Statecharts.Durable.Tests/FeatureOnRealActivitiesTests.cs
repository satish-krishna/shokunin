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
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 5 of the activity-spine slice A (2026-08-22) -- the marquee proof: the <c>feature</c>
/// domain's full lifecycle (<c>plan -&gt; build -&gt; test -&gt; deploy -&gt; done</c>) driven end to
/// end by REAL activity workflows (Task 2's <c>build-wf</c>/<c>test-wf</c>/<c>deploy-wf</c>) launched
/// by <see cref="WorkflowActivityLauncher"/> (Task 3), with <see cref="ActivityLifecycleSubscriber"/>
/// (this task) reading each activity's completion off <see cref="ILifeCycleEventHub"/> and dispatching
/// the next event through <see cref="ActivityOutcomeDispatcher"/> -- NOT a scripted
/// <c>ChainingActivityLauncher</c> double. The only manual <c>Dispatch</c> call in the whole run is the
/// human PRD approval; every hop after it is driven entirely by a real activity's own completion.
/// </summary>
/// <remarks>
/// A second fixture (<c>failing.statechart.json</c> / <c>fail-wf.json</c>) proves the OTHER lifecycle
/// event this task's subscriber must route: a <c>Terminate</c>-behavior step throwing inside an
/// activity ends that activity workflow instance <see cref="WorkflowStatus.Terminated"/>, and the
/// subscriber's <see cref="WorkflowCore.Models.LifeCycleEvents.WorkflowTerminated"/> handler drives
/// <see cref="ActivityOutcomeDispatcher.DispatchFailure"/> -&gt; Task 4's reserved
/// <see cref="ActivityConventions.FailedEvent"/> path -&gt; the entity ends
/// <see cref="EntityStatus.Failed"/>, never left stuck <see cref="EntityStatus.InProgress"/>.
/// </remarks>
public class FeatureOnRealActivitiesTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public FeatureOnRealActivitiesTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>
    /// The full stack: the loader plumbing (for the real activity JSON definitions), the statechart
    /// durable plumbing (def/binder/resolver/validator/dispatcher), the REAL
    /// <see cref="WorkflowActivityLauncher"/> (not a scripted double), the real Postgres-backed
    /// distributed lock (mirrors <c>DispatcherLifecycleTests.BuildHost</c> -- the invariant this
    /// suite's off-stack dispatch relies on is specifically THAT lock's non-reentrancy), and this
    /// task's two new singletons.
    /// </summary>
    private static ServiceProvider BuildHost(
        string connectionString, StatechartDefinition def, IPathBinder binder,
        IReadOnlyDictionary<string, Type> stepTypes)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        // Loader plumbing -- used to load the real activity JSON definitions (build-wf/test-wf/
        // deploy-wf, or fail-wf for the failure fixture).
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

        // Statechart durable plumbing.
        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);

        // The REAL launcher -- starts each activity as its own durable workflow-core instance,
        // referenced per ActivityConventions.BuildReference. Unlike ChainingActivityLauncher, it does
        // not script or observe the activity's outcome itself.
        services.AddSingleton<IActivityLauncher, WorkflowActivityLauncher>();

        // The real, distributed lock -- same reason DispatcherLifecycleTests uses it: the off-stack
        // dispatch invariant this subscriber relies on (OffStackDispatchInvariantTests) is specifically
        // about THIS lock's non-reentrancy, not an in-process double's.
        services.AddPostgresLocking(connectionString);
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        // This task's two new singletons.
        services.AddSingleton<ActivityOutcomeDispatcher>();
        services.AddSingleton<ActivityLifecycleSubscriber>();

        // The footgun (Task 4): every hand-built, DI-dependent step type TransitionWorkflow
        // references MUST be registered explicitly, or workflow-core silently stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // "deploy"'s declared deadline (feature.statechart.json) arms EscalationTimerWorkflow/
        // EscalationBridgeWorkflow on every entry, which reference these two DI-dependent step types.
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task High_risk_feature_walks_full_lifecycle_via_real_activities_and_the_subscriber()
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
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();
        var loaderSvc = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var subscriber = provider.GetRequiredService<ActivityLifecycleSubscriber>();

        // The three REAL activity workflow definitions (Task 2) -- not a scripted launcher.
        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "build-wf.json"))));
        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "test-wf.json"))));
        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "deploy-wf.json"))));

        registry.RegisterWorkflow(TransitionWorkflow.Build());
        registry.RegisterWorkflow(EscalationTimerWorkflow.Build());
        registry.RegisterWorkflow(EscalationBridgeWorkflow.Build());

        // Subscribe BEFORE Start(): a completion that fires before a subscriber is attached is lost
        // (spike A2's finding) -- this ordering is load-bearing, not incidental.
        subscriber.Subscribe();

        host.Start();
        try
        {
            // Create: sits in 'plan' (no activity) waiting on human PRD approval.
            await dispatcher.Create("f1", new JObject { ["title"] = "SSO login", ["riskLevel"] = "high" });

            // The ONLY manual Dispatch in this test. Every hop after this one is driven entirely by a
            // real activity completing and the subscriber routing that completion back through
            // ActivityOutcomeDispatcher.
            await dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

            EntityInstance? loaded = null;
            string[] hops = Array.Empty<string>();
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(40));
            while (DateTime.UtcNow < deadline)
            {
                using var pollScope = provider.CreateScope();
                var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
                loaded = store.Load("f1");
                hops = store.Log("f1").Select(r => $"{r.From}-{r.Event}->{r.To}").ToArray();
                if (loaded is { State: "done" } && hops.Length >= 4) break;
                await Task.Delay(200);
            }

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("done");
            loaded.Status.Should().Be(EntityStatus.Completed);

            hops.Should().ContainInOrder(
                "plan-prd.approved->build",
                "build-build.succeeded->test",
                "test-test.passed->deploy",
                "deploy-deploy.succeeded->done");
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Activity_that_throws_ends_the_entity_Failed_never_stuck_InProgress()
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
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();
        var loaderSvc = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var subscriber = provider.GetRequiredService<ActivityLifecycleSubscriber>();
        var enforcer = provider.GetRequiredService<StepErrorPolicyEnforcer>();

        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "fail-wf.json"))));
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        subscriber.Subscribe();
        host.OnStepError += enforcer.Handle;

        host.Start();
        try
        {
            // Create: "start" has no activity -> WaitingOnHuman.
            await dispatcher.Create("w1", new JObject());

            // "go" -> "working", whose activity (fail-wf) throws and terminates. The subscriber's
            // WorkflowTerminated (or WorkflowError, if that fires instead -- see the class remarks and
            // the task-5 report) handler then dispatches ActivityConventions.FailedEvent, which
            // "working" has no domain transition for -> Task 4's Failed-mark path.
            await dispatcher.Dispatch("w1", new StateEvent("go", By: "user:pm"));

            EntityInstance? loaded = null;
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(40));
            while (DateTime.UtcNow < deadline)
            {
                using var pollScope = provider.CreateScope();
                var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
                loaded = store.Load("w1");
                if (loaded is { Status: EntityStatus.Failed }) break;
                await Task.Delay(200);
            }

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("working");
            loaded.Status.Should().Be(EntityStatus.Failed);
        }
        finally
        {
            host.Stop();
        }
    }
}
