using System.Diagnostics;
using System.Threading;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// The load-bearing risk gate for statechart Activity instrumentation (one-trace-per-dispatch model):
/// does an <see cref="Activity"/> that is Current BEFORE
/// <see cref="ISyncWorkflowRunner.RunWorkflowSync{TData}"/> still flow as <see cref="Activity.Current"/>
/// INTO the workflow step bodies that runner executes? The whole design puts the root span in the
/// dispatcher and has <see cref="ApplyTransitionStep"/> stamp from/to-state tags onto
/// <see cref="Activity.Current"/> -- which only works if the ambient <see cref="Activity"/> survives
/// the sync-runner boundary (it is an <c>AsyncLocal</c>, so it should flow via <c>ExecutionContext</c>,
/// but "should" is what this probe exists to kill). If this fails, the design changes: the ambient
/// span context gets threaded explicitly into <see cref="StateEventInput"/> instead of read off
/// <see cref="Activity.Current"/>.
/// </summary>
public class ActivityContextFlowProbeTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public ActivityContextFlowProbeTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class NoOpActivityLauncher : IActivityLauncher
    {
        public Task Launch(string activityId, EntityInstance entity) => Task.CompletedTask;
    }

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
        services.AddSingleton<IActivityLauncher, NoOpActivityLauncher>();

        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Ambient_activity_flows_into_ApplyTransitionStep_across_the_sync_runner()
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
                State = "build",
                Status = EntityStatus.InProgress,
                Data = new JObject { ["title"] = "SSO login", ["riskLevel"] = "high" },
                Seq = 0,
            });
        }

        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        var host = provider.GetRequiredService<IWorkflowHost>();
        host.Start();

        // A test-local source with an all-data listener so StartActivity returns a real (non-null)
        // Activity and sets it Current. The step under test reads Activity.Current -- it does not care
        // which source created it -- so no production ActivitySource is needed to prove context flow.
        using var source = new ActivitySource("Probe.Statecharts");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Probe.Statecharts",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        try
        {
            var syncRunner = provider.GetRequiredService<ISyncWorkflowRunner>();
            var input = new StateEventInput { EntityId = "f1", Type = "build.failed", By = "user:a" };

            using var root = source.StartActivity("test.dispatch");
            root.Should().NotBeNull("the listener must sample the source for the probe to be meaningful");

            await syncRunner.RunWorkflowSync(
                TransitionWorkflow.Id, 1, input, reference: null,
                timeOut: TestTimeouts.ToFinish(TimeSpan.FromSeconds(30)), persistSate: true);

            // If Activity.Current flowed into ApplyTransitionStep across RunWorkflowSync, the step's
            // SetTag landed the leaving state onto THIS ambient activity. If it did not flow, the
            // step saw a null Current, the tag never set, and this assertion fails -- the design wall.
            root!.GetTagItem("statechart.from_state").Should().Be("build");
        }
        finally
        {
            host.Stop();
        }
    }
}
