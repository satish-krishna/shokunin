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
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 6 of the statechart-durability plan -- the full lifecycle the dispatcher enables. Mirrors
/// Plan 1's <c>FeatureLifecycleTests.High_risk_feature_walks_plan_build_retry_test_deploy_done</c>
/// hop for hop (<c>plan -&gt; build -&gt; (retry) -&gt; test -&gt; deploy -&gt; done</c>), but driven by
/// <see cref="StatechartDispatcher"/> over the durable <see cref="TransitionWorkflow"/> on real
/// Postgres, with a scripted <see cref="ChainingActivityLauncher"/> routing each activity's
/// completion back through <c>dispatcher.Dispatch</c> -- this task's chaining mechanism: an
/// activity's COMPLETION is the next event, and that call is the SAME programmatic sink Plan 4's
/// HTTP intake will sit behind.
/// </summary>
public class DispatcherLifecycleTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public DispatcherLifecycleTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // The scripted IActivityLauncher double: on each "launch" it decides the activity's outcome
    // (build fails once, then succeeds; test passes; deploy succeeds -- Plan 1 FeatureLifecycleTests'
    // ScriptedActivities script, replayed durably) and routes it back through the dispatcher's
    // Dispatch, exactly as a real launcher's async completion callback would.
    // ------------------------------------------------------------------------------------------

    private sealed class ChainingActivityLauncher : IActivityLauncher
    {
        private readonly IStatechartDispatcher _dispatcher;
        private int _builds;

        public ChainingActivityLauncher(IStatechartDispatcher dispatcher) => _dispatcher = dispatcher;

        public Task Launch(string activityId, EntityInstance entity)
        {
            StateEvent? next = activityId switch
            {
                "build-wf" => ++_builds == 1 ? new StateEvent("build.failed") : new StateEvent("build.succeeded"),
                "test-wf" => new StateEvent("test.passed"),
                "deploy-wf" => new StateEvent("deploy.succeeded"),
                _ => null,
            };
            // Off-stack: a real activity is a separate durable workflow whose COMPLETION (later, on
            // the host's own threads) dispatches the next event -- never synchronously within the
            // launching transition. This test double models that with a detached Task so Launch
            // returns immediately, the current transition completes and releases the entity lock,
            // and the next Dispatch then acquires cleanly.
            if (next is not null) _ = Task.Run(() => _dispatcher.Dispatch(entity.Id, next));
            return Task.CompletedTask;
        }
    }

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
        services.AddSingleton<IActivityLauncher, ChainingActivityLauncher>();
        // The real, distributed lock -- this test proves the full lifecycle still walks to "done"
        // through the lock via off-stack dispatch (Task 3), not just against an in-process double.
        // Task 8: backed by Postgres advisory locks (Medallion) instead of Redis -- same connection
        // this project already runs its persistence against.
        services.AddPostgresLocking(connectionString);
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        // The footgun (Task 4): every hand-built, DI-dependent step type TransitionWorkflow
        // references MUST be registered explicitly, or workflow-core silently stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // Task 7: the fixture's "deploy" state now declares a deadline, so EnterStateStep arms
        // EscalationTimerWorkflow + EscalationBridgeWorkflow on every entry to "deploy" in this
        // suite's full-lifecycle walk. Both DI-dependent step types they reference (PublishEventStep,
        // EscalationDispatchStep) need the same explicit registration as above, or the same silent
        // stall risk applies -- and both workflow definitions must be registered or StartWorkflow
        // throws for an unknown id.
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();

        // ValidateScopes: true -- proves IEntityStore is resolved through a fresh scope inside each
        // step and inside the dispatcher (not captured as a singleton).
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task High_risk_feature_walks_full_lifecycle_durably_via_the_dispatcher_on_postgres()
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

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

        registry.RegisterWorkflow(TransitionWorkflow.Build());
        registry.RegisterWorkflow(EscalationTimerWorkflow.Build());
        registry.RegisterWorkflow(EscalationBridgeWorkflow.Build());

        host.Start();
        try
        {
            // Create: sits in 'plan' (no activity) waiting on human PRD approval -- Plan 1 parity.
            await dispatcher.Create("f1", new JObject { ["title"] = "SSO login", ["riskLevel"] = "high" });

            using (var seedCheckScope = provider.CreateScope())
            {
                var store = seedCheckScope.ServiceProvider.GetRequiredService<IEntityStore>();
                var seeded = store.Load("f1");
                seeded.Should().NotBeNull();
                seeded!.State.Should().Be("plan");
                seeded.Status.Should().Be(EntityStatus.WaitingOnHuman);
            }

            // Human approves the PRD -> build launches, fails once (loops), succeeds, high-risk
            // routes to test, test passes -> deploy -> deploy succeeds -> done. Every hop after this
            // one is driven entirely by ChainingActivityLauncher calling Dispatch on completion --
            // the test makes no further Dispatch calls itself.
            await dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

            // ApplyTransitionStep's single seq-fenced Save() and its AppendLog() are two SEPARATE
            // commits (Save always lands first) -- polling on entity.State alone can observe the
            // narrow window between the LAST hop's state write and its log write, so the exit
            // condition also requires all five expected log hops to be visible, not just the state.
            EntityInstance? loaded = null;
            string[] hops = Array.Empty<string>();
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(40));
            while (DateTime.UtcNow < deadline)
            {
                using var pollScope = provider.CreateScope();
                var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
                loaded = store.Load("f1");
                hops = store.Log("f1").Select(r => $"{r.From}-{r.Event}->{r.To}").ToArray();
                if (loaded is { State: "done" } && hops.Length >= 5) break;
                await Task.Delay(200);
            }

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("done");
            loaded.Status.Should().Be(EntityStatus.Completed);

            // The transition log is the audit trail: prove the retry loop and the guarded
            // high->test hop happened, in order, exactly like Plan 1's FeatureLifecycleTests.
            hops.Should().ContainInOrder(
                "plan-prd.approved->build",
                "build-build.failed->build",
                "build-build.succeeded->test",
                "test-test.passed->deploy",
                "deploy-deploy.succeeded->done");
        }
        finally
        {
            host.Stop();
        }
    }
}
