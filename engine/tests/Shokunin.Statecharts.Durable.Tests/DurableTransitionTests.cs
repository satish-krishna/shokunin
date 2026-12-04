using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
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
/// Task 5 of the statechart-durability plan -- the heart of Plan 2: a short durable
/// workflow-core workflow (<see cref="TransitionWorkflow"/>) that applies ONE transition and dies
/// (ADR-0015), split into <see cref="ApplyTransitionStep"/> (the single <c>seq</c>-fenced write) and
/// <see cref="EnterStateStep"/> (the side-effecting activity launch), on real Postgres persistence.
/// </summary>
/// <remarks>
/// <para>
/// This proves ONE durable transition in isolation -- no dispatcher yet (Task 6). The test seeds an
/// entity directly in the Postgres-backed <see cref="IEntityStore"/> in a human-gated state
/// (<c>plan</c>), starts ONE <see cref="TransitionWorkflow"/> instance directly via
/// <c>host.StartWorkflow(TransitionWorkflow.Id, ...)</c> for <c>prd.approved</c>, and polls the
/// persisted entity row: it must advance to <c>state=build</c>/<c>seq=1</c>, the transition log must
/// record <c>plan-prd.approved-&gt;build</c> with <c>By=user:pm</c>, and the <c>build</c> activity
/// must have been launched -- observed via <see cref="ScriptedActivityLauncher"/>'s published
/// <c>activity.launched</c> event landing on a small parked <c>waitFor</c> observer workflow, NOT an
/// internal counter (this repo's "assert observable behavior" rule).
/// </para>
/// <para>
/// Every hand-built, DI-dependent step type used by <see cref="TransitionWorkflow"/>
/// (<see cref="ApplyTransitionStep"/>, <see cref="EnterStateStep"/>) is registered explicitly via
/// <c>services.AddTransient</c> in <see cref="BuildHost"/> -- Task 4 proved that workflow-core
/// SILENTLY STALLS a hand-built step type's instance forever (no error, pointer stuck
/// <c>Running</c>) if its DI-constructor dependency is not registered; only loader-built workflows
/// get load-time construction validation.
/// </para>
/// </remarks>
public abstract class DurableTransitionTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    // ------------------------------------------------------------------------------------------
    // A tiny loader-built "waitFor" observer, parked on the ScriptedActivityLauncher's published
    // event, keyed by entity id -- proves the activity launch via an observable, durable event
    // landing, not an internal call counter.
    // ------------------------------------------------------------------------------------------

    private const string ActivityLaunchObserverJson = """
    {
      "id": "activity-launch-observer",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "wait", "stepType": "noop", "waitFor": { "event": "activity.launched", "key": "f1" }, "outputPath": "$.observed" }
      ]
    }
    """;

    /// <summary>Side-effect-free filler leaf for the loader's <c>stepType</c> registry entry -- never
    /// actually runs (the <c>waitFor</c> shape replaces the declared body type entirely), mirrors
    /// <c>WaitForOnPostgresTests.NoopStep</c>/<c>HostReentrancyOnPostgresTests.NoopMarkerStep</c>.</summary>
    public sealed class NoopMarkerStep : SchemaStep<JsonObject, object>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("NoopMarkerStep", "Test step NoopMarkerStep.", "Test");

        protected override Task<object> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult<object>(new object());
    }

    // ------------------------------------------------------------------------------------------
    // Host construction -- the full engine stack (loader, for the observer) PLUS the statechart
    // durable pieces (StatechartDefinition/TransitionResolver/DataSchemaValidator singletons, the
    // hand-built TransitionWorkflow's DI-dependent step types, and IActivityLauncher).
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(IStatechartBackend backend, string json, IPathBinder binder)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        backend.AddPersistence(services, pollInterval: TimeSpan.FromMilliseconds(250));

        // Loader plumbing -- only used here for the tiny waitFor observer workflow.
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

        // Statechart durable plumbing.
        services.AddSingleton(TestCatalog.Over(json));
        services.AddSingleton(binder);
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IActivityLauncher, ScriptedActivityLauncher>();

        // The footgun (Task 4): every hand-built, DI-dependent step type TransitionWorkflow
        // references MUST be registered explicitly, or workflow-core silently stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // ValidateScopes: true -- proves IEntityStore is resolved through a fresh scope inside each
        // step (not captured as a singleton), since the entity store is registered Scoped.
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task One_durable_transition_applies_writes_and_launches_the_activity()
    {
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(backend, json, binder);

        // The entity/transition-log schema is not created by the persistence registration itself --
        // it belongs to the assembly that owns the data and is applied through that provider's own
        // ISchemaInitializer (ADR-0029), never EnsureCreated.
        await backend.InitializeSchema(provider);

        // Seed the entity directly in the store, in the human-gated "plan" state.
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
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loaderSvc = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var enforcer = provider.GetRequiredService<StepErrorPolicyEnforcer>();

        registry.RegisterWorkflow(loaderSvc.Load(ActivityLaunchObserverJson));
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        host.OnStepError += enforcer.Handle;
        host.Start();
        try
        {
            // Park the observer BEFORE driving the transition, so it is guaranteed to be listening
            // when ScriptedActivityLauncher publishes.
            var observerId = await host.StartWorkflow("activity-launch-observer", new JsonObject());

            // No dispatcher yet: a bare host.StartWorkflow drives the one transition directly.
            await host.StartWorkflow(TransitionWorkflow.Id, StateEventInput.Seed("f1", "prd.approved", by: "user:pm"));

            // Poll the persisted entity row until the transition lands. Since Task 8's SaveWithLog
            // fix, ApplyTransitionStep's seq-fenced entity write and its log append are ONE atomic
            // commit (see IEntityStore.SaveWithLog / EfEntityStore's remarks) -- there is no longer a
            // narrow window where one is visible without the other. The loop still checks both the
            // state AND the log record before treating the transition as settled: not because of a
            // commit-ordering race (there is none now), but simply so the assertion below has
            // `loaded`/`log` already populated with the settled row, avoiding a spurious extra poll
            // iteration.
            EntityInstance? loaded = null;
            IReadOnlyList<TransitionRecord> log = Array.Empty<TransitionRecord>();
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(20));
            while (DateTime.UtcNow < deadline)
            {
                using var pollScope = provider.CreateScope();
                var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
                loaded = store.Load("f1");
                log = store.Log("f1");
                if (loaded is { State: "build" } && log.Any(r =>
                    r.From == "plan" && r.Event == "prd.approved" && r.To == "build" && r.By == "user:pm"))
                {
                    break;
                }
                await Task.Delay(200);
            }

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("build");
            loaded.Status.Should().Be(EntityStatus.InProgress);
            loaded.Seq.Should().Be(1);

            log.Should().ContainSingle(r =>
                r.From == "plan" && r.Event == "prd.approved" && r.To == "build" && r.By == "user:pm");

            // The build activity was launched exactly once -- observed via the scripted launcher's
            // published outcome landing on the parked observer, not an internal counter.
            var observed = await Poll.UntilComplete(persistence, observerId, TestTimeouts.ToFinish(TimeSpan.FromSeconds(15)));
            observed.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)observed.Data)["observed"]!["activityId"]!.GetValue<string>().Should().Be("build-wf");
        }
        finally
        {
            host.Stop();
        }
    }
}

public class PostgresDurableTransitionTests : DurableTransitionTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresDurableTransitionTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

/// <summary>
/// The same durable transition against a real mongod. This is the coverage whose absence let
/// <c>TransitionWorkflow</c> ship a workflow data type Mongo rejects outright (ADR-0032).
/// </summary>
public class MongoDurableTransitionTests : DurableTransitionTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoDurableTransitionTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
