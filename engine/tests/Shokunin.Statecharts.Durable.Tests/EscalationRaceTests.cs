using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 7 of the statechart-durability plan -- the deadline-honest gate (ADR-0019): a state's
/// <c>deadline</c> arms a durable escalation timer (<see cref="EscalationTimerWorkflow"/> +
/// <see cref="EscalationBridgeWorkflow"/>) racing the human/automated decision. Exactly one of the
/// two must win, deterministically, on real Postgres:
/// </summary>
/// <remarks>
/// <list type="number">
/// <item><description><b>Decision wins</b>: <c>deploy.succeeded</c> arrives before the (short, test-only)
/// deadline elapses -- the entity reaches <c>done</c>; the later-firing timer's
/// <c>deploy.timed-out</c> is a no-op, dropped by the dispatcher's epoch gate (Task 6) because the
/// deploy-&gt;done transition already advanced <c>seq</c> past the armed epoch.</description></item>
/// <item><description><b>Timer wins</b>: no decision arrives -- the timer fires, the bridge turns its
/// publish into a <c>Dispatch</c> call carrying the still-current armed <c>seq</c>, and the entity
/// routes <c>deploy.timed-out -&gt; build</c>.</description></item>
/// </list>
/// <para>
/// The fixture's own <c>deploy</c> deadline is deliberately long ("00:02:00", see
/// <c>feature.statechart.json</c>'s own comment-equivalent reasoning in <c>DispatcherLifecycleTests</c>)
/// so it never races that OTHER suite's full-lifecycle walk. This test overrides it, on its own
/// freshly-loaded <see cref="StatechartDefinition"/> instance only, to a short "00:00:02" so the race
/// settles fast -- loader output is a plain mutable object graph (Task 1 parity), and each test here
/// loads its own copy, so this mutation cannot leak into any other test.
/// </para>
/// </remarks>
public class EscalationRaceTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public EscalationRaceTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // A scripted IActivityLauncher double, mirroring DispatcherLifecycleTests' ChainingActivityLauncher,
    // but under this test's own control: build always succeeds on its FIRST launch only (a second
    // launch -- reached only in the "timer wins" case, where deploy.timed-out routes back to build --
    // is left parked, so the test settles on "build" instead of looping back into "deploy" and
    // re-arming forever). deploy either fires deploy.succeeded immediately ("decision wins") or does
    // nothing, leaving deploy parked for its own armed timer to fire ("timer wins").
    // ------------------------------------------------------------------------------------------

    private sealed class ControlledActivityLauncher : IActivityLauncher
    {
        private readonly IStatechartDispatcher _dispatcher;
        private readonly bool _decisionFirst;
        private int _buildLaunches;

        public ControlledActivityLauncher(IStatechartDispatcher dispatcher, bool decisionFirst)
        {
            _dispatcher = dispatcher;
            _decisionFirst = decisionFirst;
        }

        public Task Launch(string activityId, EntityInstance entity)
        {
            // Off-stack (per Task 3's off-stack invariant): a real activity is a separate durable
            // workflow whose COMPLETION dispatches the next event, never synchronously within the
            // launching transition. Dispatching on-stack here would re-enter Dispatch's per-entity
            // lock for the SAME key the outer transition still holds while this step runs -- a
            // self-deadlock once the lock lands.
            if (activityId == "build-wf" && ++_buildLaunches == 1)
            {
                _ = Task.Run(() => _dispatcher.Dispatch(entity.Id, new StateEvent("build.succeeded")));
            }
            else if (activityId == "deploy-wf" && _decisionFirst)
            {
                _ = Task.Run(() => _dispatcher.Dispatch(entity.Id, new StateEvent("deploy.succeeded")));
            }
            return Task.CompletedTask;
        }
    }

    private static ServiceProvider BuildHost(
        string connectionString, StatechartDefinition def, IPathBinder binder, bool decisionFirst)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        // This test does not test lock DISTRIBUTION -- an in-process lock double is enough (avoids
        // spinning a Redis container for an incidental dispatcher test). Real Redis coverage lives in
        // DoubleLaunchSerializeTests and DispatcherLifecycleTests.
        services.AddSingleton<IEntityLock, InMemoryEntityLock>();
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();
        services.AddSingleton<IActivityLauncher>(
            sp => new ControlledActivityLauncher(sp.GetRequiredService<IStatechartDispatcher>(), decisionFirst));

        // The footgun (Task 4): every hand-built, DI-dependent step type these workflows reference
        // MUST be registered explicitly, or workflow-core silently stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Theory]
    [InlineData(/* decisionFirst */ true, "done")]
    [InlineData(/* decisionFirst */ false, "build")]
    public async Task Deadline_races_decision_to_a_single_winner(bool decisionFirst, string expectedState)
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var loader = new StatechartLoader();
        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var def = loader.Load(json);
        // Short deadline for THIS test only (see class remarks) -- does not touch the shared fixture
        // file or any other test's own loaded StatechartDefinition instance.
        def.States["deploy"].Deadline!.After = "00:00:02";
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(connectionString, def, binder, decisionFirst);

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

        host.Start();
        try
        {
            await dispatcher.Create("f1", new JObject { ["title"] = "Some feature", ["riskLevel"] = "low" });

            // plan -> build (ControlledActivityLauncher immediately fires build.succeeded) ->
            // deploy (arms the escalation timer + bridge; ControlledActivityLauncher either fires
            // deploy.succeeded immediately (decisionFirst) or leaves deploy parked for its timer).
            await dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

            // Poll until the entity settles in expectedState -- generous enough to cover the 2s
            // deadline plus poll-interval slack for the "timer wins" case.
            EntityInstance? loaded = null;
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(20));
            while (DateTime.UtcNow < deadline)
            {
                using var pollScope = provider.CreateScope();
                var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
                loaded = store.Load("f1");
                if (loaded is { State: var s } && s == expectedState)
                {
                    break;
                }
                await Task.Delay(200);
            }

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be(expectedState);

            // Settle past the 2s deadline (generous buffer) so the LATE side of the race -- the
            // decision-wins case's stale timer, or nothing further in the timer-wins case -- has had
            // every chance to misfire before the final assertion.
            await Task.Delay(TimeSpan.FromSeconds(3));

            using var finalScope = provider.CreateScope();
            var finalStore = finalScope.ServiceProvider.GetRequiredService<IEntityStore>();
            var finalEntity = finalStore.Load("f1");
            var log = finalStore.Log("f1");

            finalEntity.Should().NotBeNull();
            finalEntity!.State.Should().Be(expectedState);

            var timedOutHops = log.Where(r => r.Event == "deploy.timed-out").ToArray();

            if (decisionFirst)
            {
                // Decision won: exactly one transition into "done", and the stale timer's
                // deploy.timed-out never even reached a write (epoch-gated at Dispatch, Task 6) --
                // no stray log entry, no double-apply.
                finalEntity.Status.Should().Be(EntityStatus.Completed);
                log.Should().ContainSingle(r => r.From == "deploy" && r.Event == "deploy.succeeded" && r.To == "done");
                timedOutHops.Should().BeEmpty();
            }
            else
            {
                // Timer won: exactly one deploy.timed-out transition, routed to "build".
                timedOutHops.Should().ContainSingle();
                timedOutHops[0].From.Should().Be("deploy");
                timedOutHops[0].To.Should().Be("build");
                log.Should().NotContain(r => r.From == "deploy" && r.Event == "deploy.succeeded");
            }
        }
        finally
        {
            host.Stop();
        }
    }
}
