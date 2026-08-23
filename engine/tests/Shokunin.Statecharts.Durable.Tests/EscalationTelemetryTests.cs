using System.Collections.Concurrent;
using System.Threading;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Escalation observability (arm + cancel). In the slice-per-trace model these two run INSIDE the
/// dispatch slice (EnterStateStep arms under the dispatch span; ApplyTransitionStep's cancel-on-exit
/// runs under the next dispatch span), so each earns a child span plus a log. "Fire" needs no separate
/// instrumentation: the timer's fire arrives as a normal <see cref="IStatechartDispatcher.Dispatch"/>
/// of the timeout event, already fully traced by the dispatch span/logs (a stale fire shows up as the
/// <c>dropped_stale</c> span+warning). Walk mirrors <c>EscalationCancelOnExitTests</c>.
/// </summary>
public class EscalationTelemetryTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public EscalationTelemetryTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class AutoBuildLauncher : IActivityLauncher
    {
        private readonly IStatechartDispatcher _dispatcher;
        public AutoBuildLauncher(IStatechartDispatcher dispatcher) => _dispatcher = dispatcher;

        public System.Threading.Tasks.Task Launch(string activityId, EntityInstance entity)
        {
            if (activityId == "build-wf")
                _ = System.Threading.Tasks.Task.Run(() => _dispatcher.Dispatch(entity.Id, new StateEvent("build.succeeded")));
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }

    private static ServiceProvider BuildHost(
        string connectionString, StatechartDefinition def, IPathBinder binder, CapturingLoggerProvider logs)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs));
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IEntityLock, InMemoryEntityLock>();
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();
        services.AddSingleton<IActivityLauncher>(sp => new AutoBuildLauncher(sp.GetRequiredService<IStatechartDispatcher>()));

        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Arming_and_cancelling_a_deadline_each_emit_a_span_and_a_log()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var loader = new StatechartLoader();
        var json = System.IO.File.ReadAllText(System.IO.Path.Combine("fixtures", "feature.statechart.json"));
        var def = loader.Load(json);
        // Scaled with the completion waits below, deliberately. This deadline is a GUARD, not a
        // timing the scenario measures: it is picked to sit beyond the test's patience so it never
        // fires. The waits below are TestTimeouts.ToFinish-scaled, so leaving this fixed would
        // invert the margin on a slow runner -- a 10s wait becomes 30s while the guard stays 20s,
        // and the deadline fires inside a test that asserts it does not.
        def.States["deploy"].Deadline!.After = TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)).ToString("c");
        var binder = new BinderRegistry().Resolve("jmespath");

        var logs = new CapturingLoggerProvider();
        using var provider = BuildHost(connectionString, def, binder, logs);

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

        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Shokunin.Statecharts",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        host.Start();
        try
        {
            await dispatcher.Create("f1", new JObject { ["title"] = "Some feature", ["riskLevel"] = "low" });
            await dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

            // plan -> build -> deploy: entering deploy arms the escalation timer+bridge.
            var deployed = await PollUntilState(provider, "f1", "deploy", TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));
            deployed.Should().NotBeNull();

            // ApplyTransitionStep (whose write PollUntilState observes) and EnterStateStep (which
            // emits the arm span) are two SEPARATE workflow-core pointers of the same instance -- the
            // entity write landing is no guarantee the next pointer has already run and disposed its
            // span. Poll for the span itself, the same way the cancel span below already does, instead
            // of assuming it is there the instant the entity state is visible.
            var armDeadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(10));
            while (DateTime.UtcNow < armDeadline
                   && !spans.Any(a => a.OperationName == "statechart.escalation.arm"))
            {
                await System.Threading.Tasks.Task.Delay(100);
            }

            spans.Should().Contain(a => a.OperationName == "statechart.escalation.arm",
                "entering a deadline state must emit an arm span");
            logs.Entries.Should().Contain(
                e => e.Level == LogLevel.Information
                     && System.Text.RegularExpressions.Regex.IsMatch(e.Message, "(?i)arm"),
                "arming a deadline must leave a log");

            // The decision wins before the 20s deadline: leaving deploy cancels the armed pair.
            await dispatcher.Dispatch("f1", new StateEvent("deploy.succeeded"));
            var done = await PollUntilState(provider, "f1", "done", TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));
            done!.State.Should().Be("done");

            // Cancel-on-exit runs inside the deploy.succeeded dispatch; give it a beat to terminate.
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(10));
            while (DateTime.UtcNow < deadline
                   && !spans.Any(a => a.OperationName == "statechart.escalation.cancel"))
            {
                await System.Threading.Tasks.Task.Delay(100);
            }

            spans.Should().Contain(a => a.OperationName == "statechart.escalation.cancel",
                "leaving a deadline state before it fires must emit a cancel span");
            logs.Entries.Should().Contain(
                e => e.Level == LogLevel.Information
                     && System.Text.RegularExpressions.Regex.IsMatch(e.Message, "(?i)cancel"),
                "cancelling an armed deadline must leave a log");
        }
        finally
        {
            host.Stop();
        }
    }

    private static async System.Threading.Tasks.Task<EntityInstance?> PollUntilState(
        ServiceProvider provider, string id, string expected, TimeSpan timeout)
    {
        EntityInstance? loaded = null;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            using var scope = provider.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            loaded = store.Load(id);
            if (loaded is not null && loaded.State == expected) return loaded;
            await System.Threading.Tasks.Task.Delay(200);
        }
        return loaded;
    }
}
