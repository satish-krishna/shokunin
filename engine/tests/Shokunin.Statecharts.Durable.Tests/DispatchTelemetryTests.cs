using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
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

    /// <summary>Blows up EnterStateStep. Both transition steps are ErrorBehavior=Terminate, so the
    /// TransitionWorkflow instance TERMINATES and RunWorkflowSync RETURNS it rather than throwing --
    /// which is precisely the branch
    /// <see cref="Dispatch_marks_the_span_error_when_the_transition_terminates"/> covers.</summary>
    private sealed class ThrowingActivityLauncher : IActivityLauncher
    {
        public System.Threading.Tasks.Task Launch(string activityId, EntityInstance entity)
            => throw new InvalidOperationException($"launcher refused to launch '{activityId}'.");
    }

    // ActivityListener is process-global. This project serializes collections via xunit.runner.json,
    // but the assertions must not DEPEND on that: filter captured dispatch spans to the test's own
    // entity id so a future parallelism change can never contaminate a ContainSingle here.
    private static Activity DispatchSpanFor(System.Collections.Concurrent.ConcurrentQueue<Activity> spans, string id) =>
        spans.Where(a => a.OperationName == "statechart.dispatch"
                         && (string?)a.GetTagItem("statechart.entity_id") == id)
             .Should().ContainSingle().Subject;

    private static ServiceProvider BuildHost(
        string connectionString, string json, IPathBinder binder, IActivityLauncher? launcher = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(TestCatalog.Over(json));
        services.AddSingleton(binder);
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton(launcher ?? new NoopActivityLauncher());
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

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(connectionString, json, binder);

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
                Data = new JsonObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 5,
                CreatedUtc = DateTime.UtcNow,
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
            var outcome = await dispatcher.Dispatch("f1", new StateEvent("deploy.timed-out", ArmedSeq: 4));

            outcome.Should().Be(
                DispatchOutcome.DroppedStale,
                "the returned verdict must agree with the span tag, not merely coexist with it");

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

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(connectionString, json, binder);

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
                Data = new JsonObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 0,
                CreatedUtc = DateTime.UtcNow,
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
            var outcome = await dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

            outcome.Should().Be(DispatchOutcome.Transitioned);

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

    /// <summary>
    /// The PRE-FLIGHT failure: Dispatch loads the entity itself (it needs the entity's own
    /// entityType for the lock key and the span tag), so an unknown id never reaches a
    /// TransitionWorkflow at all. Distinct from
    /// <see cref="Dispatch_marks_the_span_error_when_the_transition_terminates"/>, which covers the
    /// OTHER error exit -- a started transition whose step blew up.
    /// </summary>
    [Fact]
    public async Task Dispatch_marks_the_span_error_when_the_entity_does_not_exist()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(connectionString, json, binder);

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
            // No entity seeded. Since the catalog rewire (slice 2 Task 4) Dispatch loads the entity
            // itself -- it needs the entity's own entityType for the lock key and the span tag -- so an
            // unknown id fails here rather than inside a started TransitionWorkflow. Either way, a
            // dispatch that blew up must NOT be indistinguishable from one that never set an outcome.
            var act = async () => await dispatcher.Dispatch("ghost", new StateEvent("prd.approved", By: "user:pm"));

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ghost*");
            DispatchSpanFor(captured, "ghost").GetTagItem("statechart.outcome").Should().Be("error");
        }
        finally
        {
            host.Stop();
        }
    }

    /// <summary>
    /// The OTHER error exit, and the one no other test in this project reaches: a transition that was
    /// really started and then TERMINATED because a step threw (both steps are
    /// ErrorBehavior=Terminate). <c>RunWorkflowSync</c> RETURNS that terminated instance instead of
    /// throwing, so without the span's outcome tag a blown-up dispatch would be indistinguishable in a
    /// trace from a perfectly normal one -- the exact silent seam Dispatch's own comment calls out.
    /// Both halves of that branch's guarantee are asserted: the span says <c>error</c>, AND the call
    /// does not rethrow (a race-loser terminating cleanly and being re-dispatched by its caller is the
    /// established contract -- ADR-0022, ConcurrentEventsSerializeTests).
    /// </summary>
    /// <remarks>
    /// No polling and no deadline anywhere in this test: the transition runs synchronously to
    /// completion inside the awaited <c>Dispatch</c> call (RunWorkflowSync under the per-entity lock),
    /// and the dispatch span is disposed -- so captured -- before that await returns. There is nothing
    /// eventual to wait for, hence nothing to classify against TestTimeouts.
    /// </remarks>
    [Fact]
    public async Task Dispatch_marks_the_span_error_when_the_transition_terminates()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        // The launcher throws, so EnterStateStep -- downstream of ApplyTransitionStep's own write --
        // fails and terminates the instance. Failing in the SIDE-EFFECTING step is deliberate: it is
        // the realistic shape of this branch (an activity that will not start), and it leaves
        // ApplyTransitionStep's single seq-fenced write intact, so the test is about the span outcome
        // and nothing else.
        using var provider = BuildHost(connectionString, json, binder, new ThrowingActivityLauncher());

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
                Id = "t1",
                EntityType = "feature",
                DefinitionId = TestCatalog.DefinitionId,
                DefinitionVersion = TestCatalog.Version,
                State = "plan",
                Status = EntityStatus.WaitingOnHuman,
                Data = new JsonObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 0,
                CreatedUtc = DateTime.UtcNow,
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
            // "plan" --prd.approved--> "build", and "build" declares activity "build-wf", so
            // EnterStateStep calls the throwing launcher and the instance terminates.
            var outcome = await dispatcher.Dispatch("t1", new StateEvent("prd.approved", By: "user:pm"));

            outcome.Should().Be(DispatchOutcome.Error);

            DispatchSpanFor(captured, "t1").GetTagItem("statechart.outcome").Should().Be("error");
        }
        finally
        {
            host.Stop();
        }
    }

    /// <summary>
    /// The unhandled path, which the telemetry suite otherwise covers only through
    /// <c>DispatchLoggingTests</c>: an event no transition in the entity's current state matches. No
    /// write occurs, and the verdict must still reach the caller.
    /// </summary>
    [Fact]
    public async Task An_unhandled_event_returns_DroppedUnhandled()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(connectionString, json, binder);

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
                Data = new JsonObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 0,
                CreatedUtc = DateTime.UtcNow,
            });
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        host.Start();
        try
        {
            // Arrange the same way the sibling facts in this class do: create an entity through the
            // fixture's dispatcher, then dispatch an event no state handles.
            var outcome = await dispatcher.Dispatch("f1", new StateEvent("totally.unhandled", By: "user:x"));

            outcome.Should().Be(
                DispatchOutcome.DroppedUnhandled,
                "the unhandled drop is decided inside ApplyTransitionStep and must reach the caller");
        }
        finally
        {
            host.Stop();
        }
    }
}
