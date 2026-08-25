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
using Shokunin.Locking.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 6 of Plan 3 (statechart-plan3-per-entity-lock) -- makes the off-stack-completion invariant
/// Task 3 relied on EXPLICIT and regression-guarded. <see cref="StatechartDispatcher.Dispatch"/>
/// acquires a per-entity <see cref="Locking.IEntityLock"/> and runs the transition SYNCHRONOUSLY to
/// completion under it (Plan 3 Tasks 2-4). That lock is NOT reentrant per key: an
/// <see cref="IActivityLauncher.Launch"/> that calls back into <c>Dispatch</c> for the SAME entity
/// SYNCHRONOUSLY -- on the launching transition's own call stack, while the outer <c>Dispatch</c>
/// still holds the lock -- re-requests the same lock key and self-deadlocks (the lock has no notion
/// of "the current holder is calling again"; it just blocks until its own wait elapses). Task 3
/// already fixed the real test doubles (<see cref="DispatcherLifecycleTests.ChainingActivityLauncher"/>,
/// and the fixtures used elsewhere) to dispatch completions off-stack via a detached <c>Task.Run</c>
/// instead. This class is the guard: it proves BOTH shapes directly against the SAME fixture, so a
/// future regression to on-stack dispatch (in a new test double, or worse, a real launcher) fails
/// loudly and fast instead of silently hanging a suite.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the deadlock assertion must be bounded.</b> The on-stack fact never awaits the outer
/// <c>Dispatch</c> call directly -- it races it against a 5-second <c>Task.Delay</c> via
/// <c>Task.WhenAny</c> and asserts the delay wins. The outer <c>Dispatch</c> task is then abandoned:
/// <see cref="Shokunin.Locking.DistributedLockEntityLock.Acquire"/> (Task 8: Postgres advisory locks via
/// Medallion, in for Redis) blocks until its own 30-second <c>wait</c>
/// elapses and throws <see cref="TimeoutException"/>, which unwinds through
/// <see cref="EnterStateStep"/> whose <see cref="WorkflowCore.Models.WorkflowStep.ErrorBehavior"/> is
/// <see cref="WorkflowCore.Models.WorkflowErrorHandling.Terminate"/> (Task 10 of the durability plan)
/// -- so the abandoned instance terminates cleanly on its own roughly 30s later; it never retries
/// unbounded (ADR-0009's trap) and never wedges the test process. Mirrors
/// <see cref="TransitionCrashRecoveryTests"/>' abandoned-host1 pattern: the host here is likewise
/// never <c>Stop()</c>ed/disposed, because <c>IWorkflowHost.Stop()</c> blocks on an in-flight step's
/// Task exactly the way a real process crash does not wait for graceful shutdown either.
/// </para>
/// </remarks>
public class OffStackDispatchInvariantTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public OffStackDispatchInvariantTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // The two IActivityLauncher doubles -- identical scripted outcome ("build.succeeded" on
    // "build-wf", nothing on any other activity), differing ONLY in whether the completion's
    // Dispatch call happens on-stack (awaited inline, inside Launch) or off-stack (a detached
    // Task.Run, as the real ChainingActivityLauncher now does). That single difference is the
    // entire invariant under test.
    // ------------------------------------------------------------------------------------------

    private sealed class OnStackActivityLauncher : IActivityLauncher
    {
        private readonly IStatechartDispatcher _dispatcher;
        public OnStackActivityLauncher(IStatechartDispatcher dispatcher) => _dispatcher = dispatcher;

        public async Task Launch(string activityId, EntityInstance entity)
        {
            if (activityId != "build-wf") return;

            // THE REGRESSION THIS GUARDS: awaited directly, on the SAME call stack as the outer
            // Dispatch that is still holding this entity's lock. Re-requests the same lock key and
            // self-deadlocks (bounded by the lock's own 30s wait -- see the class remarks).
            await _dispatcher.Dispatch(entity.Id, new StateEvent("build.succeeded"));
        }
    }

    private sealed class OffStackActivityLauncher : IActivityLauncher
    {
        private readonly IStatechartDispatcher _dispatcher;
        public OffStackActivityLauncher(IStatechartDispatcher dispatcher) => _dispatcher = dispatcher;

        public Task Launch(string activityId, EntityInstance entity)
        {
            if (activityId == "build-wf")
            {
                // Off-stack: a detached Task.Run, exactly like ChainingActivityLauncher. Launch
                // returns immediately, the launching transition completes and releases the entity
                // lock, and this later Dispatch call then acquires cleanly.
                _ = Task.Run(() => _dispatcher.Dispatch(entity.Id, new StateEvent("build.succeeded")));
            }
            return Task.CompletedTask;
        }
    }

    private static ServiceProvider BuildHost(
        string connectionString, StatechartDefinition def, IPathBinder binder,
        Action<IServiceCollection> registerLauncher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        registerLauncher(services);

        // The REAL distributed lock (Postgres advisory, Task 8), not InMemoryEntityLock: the
        // invariant under test is specifically that lock's non-reentrancy, so a fake would prove
        // nothing.
        services.AddPostgresLocking(connectionString);
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        // The footgun (Task 4 of the durability plan): every hand-built, DI-dependent step type
        // TransitionWorkflow references MUST be registered explicitly, or workflow-core silently
        // stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static StatechartDefinition LoadDefinition() =>
        new StatechartLoader().Load(File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json")));

    [Fact]
    public async Task On_stack_activity_completion_dispatch_self_deadlocks_the_entity_lock()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);
        var def = LoadDefinition();
        var binder = new BinderRegistry().Resolve("jmespath");

        // DELIBERATELY not `using`: provider/host are abandoned at the end of this test -- see the
        // class remarks for why (mirrors TransitionCrashRecoveryTests' abandoned host1).
        var provider = BuildHost(
            connectionString, def, binder,
            s => s.AddSingleton<IActivityLauncher, OnStackActivityLauncher>());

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

        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        var host = provider.GetRequiredService<IWorkflowHost>();
        host.Start();

        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

        // Enters "build" (whose activity's on-stack Launch recursively calls Dispatch for the SAME
        // entity, under the SAME still-held lock). Un-awaited: the whole point of this assertion is
        // that this task never completes -- awaiting it directly would hang the suite.
        var dispatchTask = dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

        var finished = await Task.WhenAny(dispatchTask, Task.Delay(TimeSpan.FromSeconds(5)));
        finished.Should().NotBeSameAs(dispatchTask); // proves the deadlock, without hanging the suite

        // host/provider are DELIBERATELY never Stop()ped/disposed and dispatchTask is DELIBERATELY
        // never awaited again: dispatchTask is still genuinely parked inside
        // DistributedLockEntityLock.Acquire's wait, and IWorkflowHost.Stop() blocks forever on an
        // in-flight step's Task exactly the way TransitionCrashRecoveryTests' abandoned host1 does --
        // see the class remarks for the full reasoning on why this is harmless (Terminate error
        // behavior, isolated per-test database).
    }

    [Fact]
    public async Task Off_stack_activity_completion_dispatch_advances_past_the_launching_state()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);
        var def = LoadDefinition();
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(
            connectionString, def, binder,
            s => s.AddSingleton<IActivityLauncher, OffStackActivityLauncher>());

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
                // A distinct entity id from the on-stack fact above: both facts run against this
                // SAME class's shared PostgresFixture container, and Postgres advisory locks are
                // server-wide (not scoped to the isolated per-test database), so reusing "f1" here
                // could have this fact's lock acquisition contend with the other fact's abandoned,
                // still-held lease.
                Id = "f2",
                EntityType = "feature",
                DefinitionId = "test-def",
                DefinitionVersion = 1,
                State = "plan",
                Status = EntityStatus.WaitingOnHuman,
                Data = new JObject { ["title"] = "Some other feature", ["riskLevel"] = "high" },
                Seq = 0,
            });
        }

        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        var host = provider.GetRequiredService<IWorkflowHost>();
        host.Start();
        try
        {
            var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

            // Enters "build" and returns promptly: OffStackActivityLauncher.Launch dispatches
            // build.succeeded via a detached Task.Run instead of awaiting inline, so this outer
            // Dispatch completes and releases the entity lock instead of self-deadlocking.
            await dispatcher.Dispatch("f2", new StateEvent("prd.approved", By: "user:pm"));

            // The off-stack Dispatch call runs concurrently/afterward and drives the entity past
            // "build" (the launching state) to "test" (high-risk routing, per
            // fixtures/feature.statechart.json) -- poll-bounded, never awaited directly.
            EntityInstance? loaded = null;
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(20));
            while (DateTime.UtcNow < deadline)
            {
                using var pollScope = provider.CreateScope();
                var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
                loaded = store.Load("f2");
                if (loaded is { State: "test" }) break;
                await Task.Delay(100);
            }

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("test");
        }
        finally
        {
            host.Stop();
        }
    }
}
