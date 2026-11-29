using System;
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
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 6's epoch gate: the single home (<see cref="StatechartDispatcher.Dispatch"/>, NOT
/// <see cref="ApplyTransitionStep"/>) for dropping a late-arriving, armed event whose
/// <see cref="StateEvent.ArmedSeq"/> no longer matches the entity's current <c>Seq</c> -- the
/// mechanism that will protect against a stale escalation-timer timeout (Task 7) racing an action
/// that already moved the entity on. A same-epoch armed event is NOT gated and applies normally.
/// </summary>
/// <remarks>
/// The fixture's "deploy" state gained a second handled event, <c>deploy.timed-out -&gt; build</c>
/// (this task, alongside the escalation-timer plan it anticipates), purely so the same-epoch case
/// below has an observable state transition to assert on, not just "nothing threw".
/// </remarks>
public abstract class DispatcherEpochTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    /// <summary>Does nothing. This suite drives exactly one hop per assertion and must not let an
    /// activity chain further transitions on its own (contrast <c>DispatcherLifecycleTests</c>'
    /// <c>ChainingActivityLauncher</c>).</summary>
    private sealed class NoopActivityLauncher : IActivityLauncher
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
        services.AddSingleton<IActivityLauncher, NoopActivityLauncher>();
        // This test does not test lock DISTRIBUTION -- an in-process lock double is enough (avoids
        // spinning a Redis container for an incidental dispatcher test). Real Redis coverage lives in
        // DoubleLaunchSerializeTests and DispatcherLifecycleTests.
        services.AddSingleton<IEntityLock, InMemoryEntityLock>();
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        // The footgun (Task 4): every hand-built, DI-dependent step type TransitionWorkflow
        // references MUST be registered explicitly, or workflow-core silently stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Dispatch_drops_a_stale_epoch_event_and_applies_a_same_epoch_one_on_postgres()
    {
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(backend, json, binder);

        await backend.InitializeSchema(provider);

        // Seed directly at a non-zero epoch (seq=5) in "deploy" -- standing in for an entity that
        // has already moved several hops past whatever seq an escalation timer was armed against.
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

        host.Start();
        try
        {
            // Stale: armed at seq=4, but the entity is already at seq=5. Dispatch's epoch check
            // runs (and drops the event) synchronously, entirely inside this awaited call -- no
            // host.StartWorkflow is ever issued for a dropped event, so there is nothing eventual to
            // poll for; asserting immediately after the await is both correct and sufficient.
            await dispatcher.Dispatch("f1", new StateEvent("deploy.timed-out", ArmedSeq: 4));

            using (var checkScope = provider.CreateScope())
            {
                var store = checkScope.ServiceProvider.GetRequiredService<IEntityStore>();
                var entity = store.Load("f1");
                entity.Should().NotBeNull();
                entity!.State.Should().Be("deploy");
                entity.Seq.Should().Be(5);
                store.Log("f1").Should().BeEmpty();
            }

            // Same epoch: armed at seq=5, matching the entity's current seq -- not gated, applies
            // normally through the durable TransitionWorkflow.
            await dispatcher.Dispatch("f1", new StateEvent("deploy.timed-out", ArmedSeq: 5));

            // ApplyTransitionStep's single seq-fenced Save() and its AppendLog() are two SEPARATE
            // commits (Save always lands first) -- polling on entity.State alone can observe the
            // narrow window between them, so the exit condition also requires the log record to be
            // visible, not just the state.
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
                    r.From == "deploy" && r.Event == "deploy.timed-out" && r.To == "build"))
                {
                    break;
                }
                await Task.Delay(200);
            }

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("build");
            loaded.Seq.Should().Be(6);

            log.Should().ContainSingle(r =>
                r.From == "deploy" && r.Event == "deploy.timed-out" && r.To == "build");
        }
        finally
        {
            host.Stop();
        }
    }
}

public class PostgresDispatcherEpochTests : DispatcherEpochTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresDispatcherEpochTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

public class MongoDispatcherEpochTests : DispatcherEpochTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoDispatcherEpochTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
