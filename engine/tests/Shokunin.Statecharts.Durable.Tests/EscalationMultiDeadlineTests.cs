using FluentAssertions;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Regression for the escalation cross-wiring defect (code-review finding on PR #15): the escalation
/// timer's publish and the bridge's wait were correlated on the entity id ALONE, under one CONSTANT
/// <see cref="EscalationTimerWorkflow.FiredEventName"/>. When one entity has two live deadline
/// bridges at once -- it entered a deadline state, left it via a decision (nothing cancels the first
/// timer/bridge), then entered a SECOND deadline state -- the first timer's fire wakes BOTH bridges
/// (workflow-core delivers a published event to every subscription matching name+key). Both dispatch,
/// both are epoch-gated out, and both bridges COMPLETE. The second, still-valid deadline then has no
/// parked subscriber left and is silently lost.
/// </summary>
/// <remarks>
/// This needs no concurrency -- it is a plain sequential walk through two deadline states, which for
/// any real lifecycle is the normal case. The fix keys the timer/bridge correlation on
/// (entityId, armedSeq) so each timer wakes only its own bridge.
/// </remarks>
public abstract class EscalationMultiDeadlineTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    // No state in the two-deadline fixture declares an activity: the walk is driven purely by the
    // two events this test dispatches plus the two escalation timers, so the launcher is never called.
    private sealed class NoopLauncher : IActivityLauncher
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
        services.AddSingleton<IActivityLauncher, NoopLauncher>();
        // This test does not test lock DISTRIBUTION -- an in-process lock double is enough (avoids
        // spinning a Redis container for an incidental dispatcher test). Real Redis coverage lives in
        // DoubleLaunchSerializeTests and DispatcherLifecycleTests.
        services.AddSingleton<IEntityLock, InMemoryEntityLock>();
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Second_deadline_fires_when_an_entity_passes_through_two_deadline_states()
    {
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "two-deadline.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        using var provider = BuildHost(backend, json, binder);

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
            await dispatcher.Create("w1", TestCatalog.DefinitionId, TestCatalog.Version, new JsonObject { ["name"] = "widget" });

            // Dispatch is async (it queues a durable transition and returns), so each event must be
            // observed to land before the next is sent -- otherwise alpha.done races ahead of go and
            // is dropped as unhandled against the still-"start" entity.

            // start -> alpha: arms alpha's 3s timer + bridge (armedSeq = 1).
            await dispatcher.Dispatch("w1", new StateEvent("go"));
            (await PollUntilState(provider, "w1", "alpha", TestTimeouts.ToFinish(TimeSpan.FromSeconds(10))))!
                .State.Should().Be("alpha");

            // alpha -> beta: arms beta's 6s timer + bridge (armedSeq = 2), well before alpha's 3s
            // timer fires. alpha.done is a decision-driven exit from a deadline state, so Task 8's
            // cancel-on-exit (ADR-0022 (d)) now TERMINATES alpha's own timer + bridge (armedSeq = 1)
            // right here, rather than leaving them parked -- this test's regression coverage below is
            // about the correlation KEY being scoped per (entityId, armedSeq), not about whether an
            // exited state's pair is still sitting around.
            await dispatcher.Dispatch("w1", new StateEvent("alpha.done"));
            (await PollUntilState(provider, "w1", "beta", TestTimeouts.ToFinish(TimeSpan.FromSeconds(10))))!
                .State.Should().Be("beta");

            // beta's deadline must fire and route beta -> escalated. With the entity-only correlation
            // key, alpha's 3s timer wakes AND completes beta's bridge too (one published event reaches
            // every subscription matching name+key), so beta's own timer fires into no parked
            // subscriber and this deadline is silently lost -- the entity is stuck in beta.
            var final = await PollUntilState(provider, "w1", "escalated", TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));

            final.Should().NotBeNull();
            final!.State.Should().Be("escalated");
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
}

public class PostgresEscalationMultiDeadlineTests : EscalationMultiDeadlineTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresEscalationMultiDeadlineTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

public class MongoEscalationMultiDeadlineTests : EscalationMultiDeadlineTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoEscalationMultiDeadlineTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
