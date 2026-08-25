using FluentAssertions;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
/// The "both" half of the observability design (traces AND structured logs): the silent-drop points
/// must ALSO speak through <see cref="ILogger"/>, so the machine can be watched at a console during
/// review/debug, not only queried in a trace backend. This asserts the actual captured log output
/// (via <see cref="CapturingLoggerProvider"/>), not a mock interaction count.
/// </summary>
public class DispatchLoggingTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public DispatchLoggingTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class NoopActivityLauncher : IActivityLauncher
    {
        public System.Threading.Tasks.Task Launch(string activityId, EntityInstance entity)
            => System.Threading.Tasks.Task.CompletedTask;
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
        services.AddSingleton<IActivityLauncher, NoopActivityLauncher>();
        services.AddSingleton<IEntityLock, InMemoryEntityLock>();
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Dispatch_logs_a_warning_when_the_epoch_gate_drops_a_stale_event()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var loader = new StatechartLoader();
        var json = System.IO.File.ReadAllText(System.IO.Path.Combine("fixtures", "feature.statechart.json"));
        var def = loader.Load(json);
        var binder = new BinderRegistry().Resolve("jmespath");

        var logs = new CapturingLoggerProvider();
        using var provider = BuildHost(connectionString, def, binder, logs);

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

        host.Start();
        try
        {
            // Stale: armed at seq=4, entity already at seq=5. Dropped -- and today, silently.
            await dispatcher.Dispatch("f1", new StateEvent("deploy.timed-out", ArmedSeq: 4));

            logs.Entries.Should().Contain(
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("f1")
                     && System.Text.RegularExpressions.Regex.IsMatch(e.Message, "(?i)stale|dropped"),
                "the epoch-gate drop must be visible at the console, not silent");
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Dispatch_logs_when_an_event_matches_no_transition_and_is_dropped()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var loader = new StatechartLoader();
        var json = System.IO.File.ReadAllText(System.IO.Path.Combine("fixtures", "feature.statechart.json"));
        var def = loader.Load(json);
        var binder = new BinderRegistry().Resolve("jmespath");

        var logs = new CapturingLoggerProvider();
        using var provider = BuildHost(connectionString, def, binder, logs);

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

        host.Start();
        try
        {
            // "plan" handles prd.approved; this event matches nothing -> the runtime drops it silently
            // today ("the button did nothing"). It must leave a trail.
            await dispatcher.Dispatch("f1", new StateEvent("totally.unhandled", By: "user:x"));

            // Give the durable no-op run a moment to reach ApplyTransitionStep's unhandled branch.
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(15));
            while (DateTime.UtcNow < deadline
                   && !logs.Entries.Any(e => e.Message.Contains("totally.unhandled")))
            {
                await Task.Delay(100);
            }

            logs.Entries.Should().Contain(
                e => e.Message.Contains("totally.unhandled")
                     && System.Text.RegularExpressions.Regex.IsMatch(e.Message, "(?i)unhandled|no transition|dropped"),
                "an event that matches no transition must leave a trail, not vanish");
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Dispatch_logs_the_committed_transition()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var loader = new StatechartLoader();
        var json = System.IO.File.ReadAllText(System.IO.Path.Combine("fixtures", "feature.statechart.json"));
        var def = loader.Load(json);
        var binder = new BinderRegistry().Resolve("jmespath");

        var logs = new CapturingLoggerProvider();
        using var provider = BuildHost(connectionString, def, binder, logs);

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

        host.Start();
        try
        {
            await dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(15));
            while (DateTime.UtcNow < deadline
                   && !logs.Entries.Any(e => e.Message.Contains("build") && e.Message.Contains("plan")))
            {
                await Task.Delay(100);
            }

            logs.Entries.Should().Contain(
                e => e.Level == LogLevel.Information
                     && e.Message.Contains("plan") && e.Message.Contains("build")
                     && e.Message.Contains("prd.approved"),
                "a committed transition should be traceable at the console");
        }
        finally
        {
            host.Stop();
        }
    }
}
