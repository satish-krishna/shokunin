using System.Collections.Concurrent;
using System.Threading;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// The observability payoff (one-trace-per-dispatch model): every inbound event produces exactly one
/// <c>statechart.dispatch</c> span, and the span's <c>statechart.outcome</c> tag makes visible what
/// the code otherwise does SILENTLY -- most importantly the epoch-gate drop of a stale escalation
/// timeout (<see cref="StatechartDispatcher.Dispatch"/>'s early <c>return</c>), which today vanishes
/// with no signal anywhere. Asserts observable span behavior via an <see cref="ActivityListener"/>,
/// not an internal counter (this repo's rule).
/// </summary>
public class DispatchTelemetryTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public DispatchTelemetryTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class NoopActivityLauncher : IActivityLauncher
    {
        public System.Threading.Tasks.Task Launch(string activityId, EntityInstance entity)
            => System.Threading.Tasks.Task.CompletedTask;
    }

    // ActivityListener is process-global. This project serializes collections via xunit.runner.json,
    // but the assertions must not DEPEND on that: filter captured dispatch spans to the test's own
    // entity id so a future parallelism change can never contaminate a ContainSingle here.
    private static Activity DispatchSpanFor(System.Collections.Concurrent.ConcurrentQueue<Activity> spans, string id) =>
        spans.Where(a => a.OperationName == "statechart.dispatch"
                         && (string?)a.GetTagItem("statechart.entity_id") == id)
             .Should().ContainSingle().Subject;

    private static ServiceProvider BuildHost(string connectionString, StatechartDefinition def, IPathBinder binder)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IActivityLauncher, NoopActivityLauncher>();
        services.AddSingleton<IEntityLock, InMemoryEntityLock>();
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Dispatch_emits_a_dispatch_span_marking_a_stale_epoch_event_dropped()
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

        using (var seedScope = provider.CreateScope())
        {
            var store = seedScope.ServiceProvider.GetRequiredService<IEntityStore>();
            store.Create(new EntityInstance
            {
                Id = "f1",
                EntityType = "feature",
                DefinitionId = "test-def",
                DefinitionVersion = 1,
                State = "deploy",
                Status = EntityStatus.InProgress,
                Data = new JObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 5,
            });
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        var captured = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Shokunin.Statecharts",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        host.Start();
        try
        {
            // Stale: armed at seq=4, entity already at seq=5. Dropped synchronously inside Dispatch.
            await dispatcher.Dispatch("f1", new StateEvent("deploy.timed-out", ArmedSeq: 4));

            var span = DispatchSpanFor(captured, "f1");
            span.GetTagItem("statechart.outcome").Should().Be("dropped_stale");
            span.GetTagItem("statechart.entity_id").Should().Be("f1");
            span.GetTagItem("statechart.entity_type").Should().Be("feature");
            span.GetTagItem("statechart.event_type").Should().Be("deploy.timed-out");
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Dispatch_emits_a_dispatch_span_with_the_full_transition_detail_when_it_applies()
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

        using (var seedScope = provider.CreateScope())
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
                Data = new JObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 0,
            });
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        var captured = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Shokunin.Statecharts",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        host.Start();
        try
        {
            // A normal (un-armed) event: plan --prd.approved--> build. Runs synchronously under the
            // lock via RunWorkflowSync, so the span has stopped by the time the await returns.
            await dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

            var span = DispatchSpanFor(captured, "f1");
            span.GetTagItem("statechart.outcome").Should().Be("transitioned");
            span.GetTagItem("statechart.from_state").Should().Be("plan");
            span.GetTagItem("statechart.to_state").Should().Be("build");
            span.GetTagItem("statechart.status").Should().Be("InProgress");
            span.GetTagItem("statechart.event_by").Should().Be("user:pm");
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Dispatch_marks_the_span_error_when_the_transition_fails()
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

        var captured = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Shokunin.Statecharts",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        host.Start();
        try
        {
            // No entity seeded: ApplyTransitionStep.Load returns null and the step throws, so the
            // TransitionWorkflow terminates (ErrorBehavior=Terminate). A dispatch that blew up must
            // NOT be indistinguishable from one that never set an outcome.
            await dispatcher.Dispatch("ghost", new StateEvent("prd.approved", By: "user:pm"));

            DispatchSpanFor(captured, "ghost").GetTagItem("statechart.outcome").Should().Be("error");
        }
        finally
        {
            host.Stop();
        }
    }
}
