using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 2 of Plan 3 (statechart-plan3-per-entity-lock) -- a front-loaded risk gate, BEFORE the
/// per-entity lock rewires <see cref="Shokunin.Statecharts.Durable.IStatechartDispatcher.Dispatch"/>
/// (a future task; not this project's concern here): does
/// <see cref="ISyncWorkflowRunner.RunWorkflowSync{TData}"/> with <c>persistSate: true</c> actually
/// run one <see cref="TransitionWorkflow"/> instance to completion ON THE CALLING THREAD, and does
/// that run PERSIST (so a crash right after the call returns is recoverable by the background host,
/// exactly like every other pointer this engine writes)? No existing code path in this repo runs a
/// transition synchronously -- <see cref="DispatcherLifecycleTests"/> et al. all go through
/// fire-and-forget <c>IWorkflowHost.StartWorkflow</c> plus a polling loop. If this mechanic does not
/// compose (does not resolve, hangs, or returns without a persisted pointer), that is the wall: the
/// plan's documented fallback is the dispatcher awaiting a fire-and-forget <c>StartWorkflow</c> to a
/// terminal <see cref="WorkflowStatus"/> under the lock instead (same correctness, loses only the
/// "no polling" cleanliness) -- so this test's precise failure mode, not just pass/fail, is the
/// point.
/// </summary>
public class SyncTransitionRunTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public SyncTransitionRunTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Host construction -- mirrors DispatcherLifecycleTests.BuildHost (same AddPostgresPersistence,
    // same engine singletons, same ApplyTransitionStep/EnterStateStep transient registrations) but
    // WITHOUT the dispatcher/IActivityLauncher wiring: this test drives exactly one transition
    // directly via ISyncWorkflowRunner, and the fixture's "build" state's activity never needs to
    // launch because the scripted event, "build.failed", is a same-state self-loop (see
    // fixtures/feature.statechart.json's "build" node) -- EnterStateStep still runs and still calls
    // IActivityLauncher.Launch on re-entry to "build", so a launcher double is still required; a
    // no-op double (never touches IWorkflowHost) keeps this test's dependency surface the smallest
    // it can be while staying faithful to the real step wiring.
    // ------------------------------------------------------------------------------------------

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

        // The footgun (Task 4 of the durability plan): every hand-built, DI-dependent step type
        // TransitionWorkflow references MUST be registered explicitly, or workflow-core silently
        // stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task RunWorkflowSync_applies_one_transition_to_completion_and_persists_on_postgres()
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
        try
        {
            var syncRunner = provider.GetRequiredService<ISyncWorkflowRunner>();
            var input = new StateEventInput { EntityId = "f1", Type = "build.failed", By = "user:a" };

            var instance = await syncRunner.RunWorkflowSync(
                TransitionWorkflow.Id, 1, input, reference: null, timeOut: TestTimeouts.ToFinish(TimeSpan.FromSeconds(30)), persistSate: true);

            // (1) It ran to completion synchronously -- the returned instance is Complete.
            instance.Status.Should().Be(WorkflowStatus.Complete);

            // (2) The entity actually advanced (the write landed): reload from the store.
            using (var scope = provider.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
                var entity = store.Load("f1");
                entity.Should().NotBeNull();
                entity!.Seq.Should().Be(1);
                entity.State.Should().Be("build"); // build.failed self-loop
                store.Log("f1").Should().ContainSingle();
            }

            // (3) It PERSISTED (crash recovery would work): the same instance id is retrievable from
            // the persistence provider after the run, proving persistSate:true wrote pointers, not
            // in-memory only.
            var persistence = provider.GetRequiredService<IPersistenceProvider>();
            var reloaded = await persistence.GetWorkflowInstance(instance.Id);
            reloaded.Should().NotBeNull();
            reloaded!.Status.Should().Be(WorkflowStatus.Complete);
        }
        finally
        {
            host.Stop();
        }
    }
}
