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
using Shokunin.TestSupport;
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
/// that run PERSIST?
/// </para>
/// <para>
/// <b>This pins workflow-core's MECHANIC, not the dispatcher's behavior, and since ADR-0035 those are
/// different.</b> The call below passes <c>persistSate: true</c> explicitly; <c>Dispatch</c> passes
/// <c>false</c> and persists nothing. Read this fact as "the runner persists when asked to", never as
/// "a transition is recoverable" -- ADR-0035 removed that guarantee deliberately and replaced it with
/// an incomplete-transition mark on the entity, pinned by <c>TransitionCrashRecoveryTests</c>. The
/// original wording here claimed a crash after the call is recoverable by the background host, which
/// is no longer true of any transition this system actually runs.
/// </para>
/// <para> No existing code path in this repo runs a
/// transition synchronously -- <see cref="DispatcherLifecycleTests"/> et al. all go through
/// fire-and-forget <c>IWorkflowHost.StartWorkflow</c> plus a polling loop. If this mechanic does not
/// compose (does not resolve, hangs, or returns without a persisted pointer), that is the wall: the
/// plan's documented fallback is the dispatcher awaiting a fire-and-forget <c>StartWorkflow</c> to a
/// terminal <see cref="WorkflowStatus"/> under the lock instead (same correctness, loses only the
/// "no polling" cleanliness) -- so this test's precise failure mode, not just pass/fail, is the
/// point.
/// </summary>
public abstract class SyncTransitionRunTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    // ------------------------------------------------------------------------------------------
    // Host construction -- mirrors DispatcherLifecycleTests.BuildHost (same persistence registration,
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

    private static ServiceProvider BuildHost(IStatechartBackend backend, string json, IPathBinder binder)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        backend.AddPersistence(services, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(TestCatalog.Over(json));
        services.AddSingleton(binder);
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
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(backend, json, binder);

        await backend.InitializeSchema(provider);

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
                CreatedUtc = DateTime.UtcNow,
            });
        }

        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        var host = provider.GetRequiredService<IWorkflowHost>();
        host.Start();
        try
        {
            var syncRunner = provider.GetRequiredService<ISyncWorkflowRunner>();
            var input = StateEventInput.Seed("f1", "build.failed", by: "user:a");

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

public class PostgresSyncTransitionRunTests : SyncTransitionRunTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresSyncTransitionRunTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

public class MongoSyncTransitionRunTests : SyncTransitionRunTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoSyncTransitionRunTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
