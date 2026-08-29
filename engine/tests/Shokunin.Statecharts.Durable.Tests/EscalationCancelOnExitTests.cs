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
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 8 (ADR-0022 carry-forward (d)): leaving a deadline state via a decision, before its armed
/// <see cref="EscalationTimerWorkflow"/> + <see cref="EscalationBridgeWorkflow"/> pair fires, must
/// TERMINATE that pair -- not merely leave it parked to wake into a benign no-op dispatch later (the
/// leak <see cref="EscalationMultiDeadlineTests"/> documents and works around, but does not close).
/// The mechanism is <see cref="EscalationCancellation"/>, proven available by
/// <c>TerminateByReferenceSpikeTests</c> and wired into <see cref="ApplyTransitionStep"/>.
/// </summary>
public abstract class EscalationCancelOnExitTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    // Neither fixture's deadline states declare an activity the test itself needs scripted -- "loop"
    // (self-loop fixture) has none at all.
    private sealed class NoopLauncher : IActivityLauncher
    {
        public Task Launch(string activityId, EntityInstance entity) => Task.CompletedTask;
    }

    // Auto-fires build.succeeded the instant build-wf launches, off-stack (Task 3's invariant),
    // so the walk reaches "deploy" without the test scripting every intermediate hop. deploy-wf's own
    // launch is left alone -- the TEST dispatches deploy.succeeded itself, on its own schedule, to
    // play the "decision wins" side of the race deliberately, the same way EscalationRaceTests does.
    private sealed class AutoBuildLauncher : IActivityLauncher
    {
        private readonly IStatechartDispatcher _dispatcher;

        public AutoBuildLauncher(IStatechartDispatcher dispatcher) => _dispatcher = dispatcher;

        public Task Launch(string activityId, EntityInstance entity)
        {
            if (activityId == "build-wf")
            {
                _ = Task.Run(() => _dispatcher.Dispatch(entity.Id, new StateEvent("build.succeeded")));
            }
            return Task.CompletedTask;
        }
    }

    private static ServiceProvider BuildHost(
        IStatechartBackend backend, string json, IPathBinder binder,
        Func<IServiceProvider, IActivityLauncher> launcherFactory)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        backend.AddPersistence(services, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(TestCatalog.Over(json));
        services.AddSingleton(binder);
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        // This test does not test lock DISTRIBUTION -- an in-process lock double is enough (avoids
        // spinning a Redis container for an incidental dispatcher test), mirroring every other
        // escalation test in this project.
        services.AddSingleton<IEntityLock, InMemoryEntityLock>();
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();
        services.AddSingleton<IActivityLauncher>(sp => launcherFactory(sp));

        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    // Quarantined by GitHub issue #45: the bridge is intermittently not findable by reference when
    // this test looks for it, roughly one local run in three, failing in under half a second. The
    // blocking CI job excludes this trait and the non-blocking flaky-quarantine job runs it, so the
    // sample keeps growing without a known intermittent gating unrelated work. Delete this trait
    // when #45 closes.
    //
    // The trait sits on the SHARED base method, so it quarantines the Mongo derivation as well as
    // the Postgres one that was observed failing. That coverage cost is deliberate and unavoidable
    // without restructuring the contract-test shape -- recorded here so the next reader does not
    // mistake it for an oversight.
    //
    // Do NOT "fix" this by adding a poll before the assertion until the cause is known. The leading
    // hypothesis is a read-visibility race, but it is equally consistent with the arming genuinely
    // not happening, and a wait would turn the second case permanently green.
    [Fact]
    [Trait("Stability", "Flaky")]
    public async Task Decision_before_deadline_terminates_the_leaving_states_armed_timer_and_bridge()
    {
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        // Long enough that the deadline never fires during this test (it proves the DECISION cancels
        // the pair, not that a stale timer's fire is merely epoch-gated) -- short enough that a
        // failing implementation (nothing cancels it) still shows up as "still Runnable" well inside
        // any sane assertion timeout, on this test's OWN copy of the definition TEXT only
        // (mirrors EscalationRaceTests' own override -- never touches the shared fixture file).
        // Scaled with this test's completion waits, deliberately: this is a GUARD chosen to sit
        // beyond the test's patience, so it has to widen when that patience widens. See
        // TestTimeouts.ToFinish.
        json = TestCatalog.WithDeadlineAfter(
            json, "deploy", TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)).ToString("c"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(
            backend, json, binder,
            sp => new AutoBuildLauncher(sp.GetRequiredService<IStatechartDispatcher>()));

        await backend.InitializeSchema(provider);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

        registry.RegisterWorkflow(TransitionWorkflow.Build());
        registry.RegisterWorkflow(EscalationTimerWorkflow.Build());
        registry.RegisterWorkflow(EscalationBridgeWorkflow.Build());

        host.Start();
        try
        {
            await dispatcher.Create("f1", TestCatalog.DefinitionId, TestCatalog.Version, new JObject { ["title"] = "Some feature", ["riskLevel"] = "low" });
            await dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

            // plan -> build (AutoBuildLauncher immediately fires build.succeeded) -> deploy, arming
            // the escalation timer + bridge keyed on deploy's entry seq.
            var deployed = await PollUntilState(provider, "f1", "deploy", TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));
            deployed.Should().NotBeNull();
            var correlationKey = EscalationTimerWorkflow.CorrelationKey("f1", deployed!.Seq);

            // RED-first evidence: the pair really is armed and parked right after entry.
            (await FindByReference(host, EscalationBridgeWorkflow.Id, correlationKey))
                .Should().NotBeNull("EnterStateStep must arm the bridge on entering deploy");
            (await FindByReference(host, EscalationTimerWorkflow.Id, correlationKey))
                .Should().NotBeNull("EnterStateStep must arm the timer on entering deploy");

            // The decision wins: leave deploy for done well before the 20s deadline.
            await dispatcher.Dispatch("f1", new StateEvent("deploy.succeeded"));
            var done = await PollUntilState(provider, "f1", "done", TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));
            done.Should().NotBeNull();
            done!.State.Should().Be("done");

            // GREEN: cancel-on-exit must terminate the pair armed for deploy's entry seq, not leave
            // it Runnable to sit parked for the remaining ~20s.
            var bridge = await PollUntilStatus(
                host, EscalationBridgeWorkflow.Id, correlationKey, WorkflowStatus.Terminated, TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));
            var timer = await PollUntilStatus(
                host, EscalationTimerWorkflow.Id, correlationKey, WorkflowStatus.Terminated, TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));

            bridge.Should().NotBeNull();
            bridge!.Status.Should().Be(WorkflowStatus.Terminated);
            timer.Should().NotBeNull();
            timer!.Status.Should().Be(WorkflowStatus.Terminated);
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Self_loop_re_entry_cancels_only_the_old_arming_not_the_new_one()
    {
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "self-loop-deadline.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(backend, json, binder, _ => new NoopLauncher());

        await backend.InitializeSchema(provider);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

        registry.RegisterWorkflow(TransitionWorkflow.Build());
        registry.RegisterWorkflow(EscalationTimerWorkflow.Build());
        registry.RegisterWorkflow(EscalationBridgeWorkflow.Build());

        host.Start();
        try
        {
            await dispatcher.Create("w1", TestCatalog.DefinitionId, TestCatalog.Version, new JObject { ["name"] = "widget" });
            await dispatcher.Dispatch("w1", new StateEvent("go"));

            var firstEntry = await PollUntilState(provider, "w1", "loop", TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));
            firstEntry.Should().NotBeNull();
            var firstArmedSeq = firstEntry!.Seq;
            var firstKey = EscalationTimerWorkflow.CorrelationKey("w1", firstArmedSeq);

            (await FindByReference(host, EscalationBridgeWorkflow.Id, firstKey)).Should().NotBeNull();
            (await FindByReference(host, EscalationTimerWorkflow.Id, firstKey)).Should().NotBeNull();

            // Self-loop: "loop" -> "loop" via a decision. Re-entry stamps a NEW armedSeq -- a
            // DISTINCT correlationKey from firstKey -- so EnterStateStep arms a second, independent
            // pair here, while ApplyTransitionStep's exit-cancel fires for the OLD (firstKey) pair.
            await dispatcher.Dispatch("w1", new StateEvent("loop.retry"));

            EntityInstance? secondEntry = null;
            var pollDeadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(10));
            while (DateTime.UtcNow < pollDeadline)
            {
                using var scope = provider.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
                var loaded = store.Load("w1");
                if (loaded is { State: "loop" } && loaded.Seq == firstArmedSeq + 1)
                {
                    secondEntry = loaded;
                    break;
                }
                await Task.Delay(200);
            }
            secondEntry.Should().NotBeNull("the self-loop must re-enter loop with an advanced seq");
            var secondKey = EscalationTimerWorkflow.CorrelationKey("w1", secondEntry!.Seq);

            // The guard is "the leaving state had a deadline" -- NEVER "target != source". A
            // self-loop still cancels the OLD arming: it cannot collide with the pair EnterStateStep
            // is about to create (or just created), because that pair carries a DIFFERENT reference.
            var oldBridge = await PollUntilStatus(
                host, EscalationBridgeWorkflow.Id, firstKey, WorkflowStatus.Terminated, TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));
            var oldTimer = await PollUntilStatus(
                host, EscalationTimerWorkflow.Id, firstKey, WorkflowStatus.Terminated, TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));
            oldBridge.Should().NotBeNull();
            oldBridge!.Status.Should().Be(WorkflowStatus.Terminated);
            oldTimer.Should().NotBeNull();
            oldTimer!.Status.Should().Be(WorkflowStatus.Terminated);

            // The NEW arming must survive untouched -- cancelling firstKey must not have collaterally
            // reached secondKey's pair (same scoping property EscalationMultiDeadlineTests protects).
            var newBridge = await FindByReference(host, EscalationBridgeWorkflow.Id, secondKey);
            var newTimer = await FindByReference(host, EscalationTimerWorkflow.Id, secondKey);
            newBridge.Should().NotBeNull();
            newBridge!.Status.Should().Be(WorkflowStatus.Runnable);
            newTimer.Should().NotBeNull();
            newTimer!.Status.Should().Be(WorkflowStatus.Runnable);
        }
        finally
        {
            host.Stop();
        }
    }

    private static async Task<EntityInstance?> PollUntilState(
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
            await Task.Delay(200);
        }
        return loaded;
    }

    // The obsolete GetWorkflowInstances(status, type, ...) overload is the only public instance-query
    // API with server-side filters at all (see TerminateByReferenceSpikeTests' remarks) -- Reference
    // is matched client-side. No status filter here (unlike EscalationCancellation's own lookup):
    // this helper is used both to find a freshly-armed (Runnable) pair and a just-terminated one.
    private static async Task<WorkflowInstance?> FindByReference(IWorkflowHost host, string workflowId, string reference)
    {
#pragma warning disable CS0612 // Obsolete: see TerminateByReferenceSpikeTests' remarks
        var instances = await host.PersistenceStore.GetWorkflowInstances(null, workflowId, null, null, 0, 200);
#pragma warning restore CS0612
        return instances.FirstOrDefault(i => i.Reference == reference);
    }

    private static async Task<WorkflowInstance?> PollUntilStatus(
        IWorkflowHost host, string workflowId, string reference, WorkflowStatus status, TimeSpan timeout)
    {
        WorkflowInstance? found = null;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            found = await FindByReference(host, workflowId, reference);
            if (found is { } instance && instance.Status == status) return instance;
            await Task.Delay(200);
        }
        return found;
    }
}

public class PostgresEscalationCancelOnExitTests : EscalationCancelOnExitTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresEscalationCancelOnExitTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

public class MongoEscalationCancelOnExitTests : EscalationCancelOnExitTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoEscalationCancelOnExitTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
