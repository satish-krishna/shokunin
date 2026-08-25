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
/// Task 7 of the activity-spine slice A (2026-08-22) -- the scale proof the spec's "done" bar
/// requires. Two tests, both against real Postgres:
///
/// (1) A genuinely multi-host lifecycle: TWO separate <see cref="IWorkflowHost"/>s (two independent
/// DI containers, each with its own <see cref="ActivityLifecycleSubscriber"/>) sharing ONE Postgres
/// database. workflow-core distributes each activity instance across the two hosts
/// non-deterministically, so some activities complete on host #2 while the driving
/// <see cref="IStatechartDispatcher"/> calls all happen through host #1 -- proving the epoch-armed
/// dispatch through the (genuinely cross-host, since both hosts share the same Postgres advisory-lock
/// space via the same connection string) per-entity distributed lock applies each outcome exactly
/// once even with two live subscribers.
///
/// (2) Deterministic idempotency: a single host's <see cref="ActivityOutcomeDispatcher.DispatchCompletion"/>
/// (the fast path) and <see cref="ActivitySweep.SweepOnce"/> (the backstop) both fire for the SAME
/// completed activity instance -- the first advances the entity, the epoch gate silently drops the
/// second.
/// </summary>
public class ActivitySpineMultiHostTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public ActivitySpineMultiHostTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>
    /// Mirrors <c>FeatureOnRealActivitiesTests.BuildHost</c> exactly -- the full real stack (loader
    /// plumbing, the REAL <see cref="WorkflowActivityLauncher"/>, the real Postgres distributed lock,
    /// <see cref="ActivityOutcomeDispatcher"/> + <see cref="ActivityLifecycleSubscriber"/> +
    /// <see cref="ActivitySweep"/>). Called twice with the SAME <paramref name="connectionString"/> for
    /// the multi-host test (two independent containers sharing one database) and once for the
    /// idempotency test.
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

        services.AddSingleton<ActivityOutcomeDispatcher>();
        services.AddSingleton<ActivityLifecycleSubscriber>();
        services.AddSingleton<ActivitySweep>();

        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // "deploy"'s declared deadline (feature.statechart.json) arms EscalationTimerWorkflow/
        // EscalationBridgeWorkflow on every entry, which reference these two DI-dependent step types.
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static void RegisterFeatureWorkflows(ServiceProvider provider)
    {
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var loaderSvc = provider.GetRequiredService<ShokuninDefinitionLoader>();

        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "build-wf.json"))));
        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "test-wf.json"))));
        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "deploy-wf.json"))));

        registry.RegisterWorkflow(TransitionWorkflow.Build());
        registry.RegisterWorkflow(EscalationTimerWorkflow.Build());
        registry.RegisterWorkflow(EscalationBridgeWorkflow.Build());
    }

    private static EntityInstance? Load(ServiceProvider provider, string id)
    {
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        return store.Load(id);
    }

    private static string[] Hops(ServiceProvider provider, string id)
    {
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        return store.Log(id).Select(r => $"{r.From}-{r.Event}->{r.To}").ToArray();
    }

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

    [Fact]
    public async Task Multi_host_lifecycle_applies_every_outcome_exactly_once()
    {
        // ONE shared database for both hosts -- the whole point is that the per-entity Postgres
        // advisory lock is genuinely cross-host here, not two isolated in-memory locks.
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var statechartLoader = new StatechartLoader();
        var def = statechartLoader.Load(File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json")));
        var binder = new BinderRegistry().Resolve("jmespath");
        var stepTypes = new Dictionary<string, Type> { ["emit-outcome"] = typeof(EmitOutcomeStep) };

        using var provider1 = BuildHost(connectionString, def, binder, stepTypes);
        using var provider2 = BuildHost(connectionString, def, binder, stepTypes);

        // Schema created ONCE -- both hosts share it (same database, same connection string).
        using (var schemaScope = provider1.CreateScope())
        {
            await new EfSchemaInitializer<StatechartDbContext>(
                schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>(), StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        RegisterFeatureWorkflows(provider1);
        RegisterFeatureWorkflows(provider2);

        var subscriber1 = provider1.GetRequiredService<ActivityLifecycleSubscriber>();
        var subscriber2 = provider2.GetRequiredService<ActivityLifecycleSubscriber>();
        // Subscribe BEFORE Start(): a completion that fires before a subscriber is attached is lost
        // (spike A2's finding) -- load-bearing on both hosts, not just one.
        subscriber1.Subscribe();
        subscriber2.Subscribe();

        var host1 = provider1.GetRequiredService<IWorkflowHost>();
        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var dispatcher1 = provider1.GetRequiredService<IStatechartDispatcher>();

        host1.Start();
        host2.Start();
        try
        {
            // Every dispatcher-facing call in this test goes through host #1. Which host actually
            // RUNS each build-wf/test-wf/deploy-wf activity instance, and which host's subscriber
            // observes its completion, is entirely workflow-core's non-deterministic choice -- do not
            // try to steer it.
            await dispatcher1.Create("f1", new JObject { ["title"] = "SSO login", ["riskLevel"] = "high" });
            await dispatcher1.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

            EntityInstance? loaded = null;
            string[] hops = Array.Empty<string>();
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(60));
            while (DateTime.UtcNow < deadline)
            {
                loaded = Load(provider1, "f1");
                hops = Hops(provider1, "f1");
                if (loaded is { State: "done" } && hops.Length >= 4) break;
                await Task.Delay(200);
            }

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("done");
            loaded.Status.Should().Be(EntityStatus.Completed);

            // The exactly-once proof: exactly these four hops, in order, no duplicates -- even though
            // TWO subscribers were live across the whole run.
            hops.Should().Equal(
                "plan-prd.approved->build",
                "build-build.succeeded->test",
                "test-test.passed->deploy",
                "deploy-deploy.succeeded->done");
        }
        finally
        {
            host1.Stop();
            host2.Stop();
        }
    }

    [Fact]
    public async Task Double_dispatch_of_the_same_completion_advances_the_entity_exactly_once()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var statechartLoader = new StatechartLoader();
        var def = statechartLoader.Load(File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json")));
        var binder = new BinderRegistry().Resolve("jmespath");
        var stepTypes = new Dictionary<string, Type> { ["emit-outcome"] = typeof(EmitOutcomeStep) };

        using var provider = BuildHost(connectionString, def, binder, stepTypes);

        using (var schemaScope = provider.CreateScope())
        {
            await new EfSchemaInitializer<StatechartDbContext>(
                schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>(), StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        RegisterFeatureWorkflows(provider);

        // Deliberately NOT subscribing -- this test drives the fast path and the sweep itself, by
        // hand, so it controls exactly when each fires.
        var host = provider.GetRequiredService<IWorkflowHost>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var launcher = provider.GetRequiredService<IActivityLauncher>();
        var outcomes = provider.GetRequiredService<ActivityOutcomeDispatcher>();
        var sweep = provider.GetRequiredService<ActivitySweep>();

        host.Start();
        try
        {
            // Seed the entity directly IN "build" at a non-trivial launch epoch, as EnterStateStep
            // would have left it after a prior (unmodeled) transition.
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

            await launcher.Launch("build-wf", entity);

            var completed = await PollForInstance(
                persistence,
                r => r.WorkflowDefinitionId == "build-wf" && r.Reference == $"activity:f1:{launchEpoch}"
                     && r.Status == WorkflowStatus.Complete,
                TestTimeouts.ToFinish(TimeSpan.FromSeconds(15)));
            completed.Should().NotBeNull("build-wf must run to completion before either dispatch path fires");

            // BOTH paths for the SAME completion, sweep first: ActivitySweep.SweepOnce() snapshots the
            // terminal-instance list up front and dispatches build.succeeded from that snapshot, moving
            // the entity to "test" and launching test-wf as a side effect -- but since the snapshot was
            // taken before that dispatch, test-wf's own (later) completion is never part of THIS pass.
            // The second call, DispatchCompletion for the SAME build-wf instance/epoch, then hits
            // StatechartDispatcher.Dispatch's epoch gate (armedSeq == launchEpoch, current Seq ==
            // launchEpoch + 1) and is silently dropped as stale -- exactly the race a live subscriber
            // and a sweep pass could produce, without also racing test-wf's own completion into the mix.
            await sweep.SweepOnce();
            await outcomes.DispatchCompletion(completed!.Id, "f1", launchEpoch);

            var after = await WaitForState(provider, "f1", e => e.State != "build", TestTimeouts.ToFinish(TimeSpan.FromSeconds(15)));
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

    private static async Task<EntityInstance> WaitForState(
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
}
