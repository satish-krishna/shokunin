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
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 4 of the activity-spine slice A (2026-08-22): the minimal <c>Failed</c> path in
/// <see cref="ApplyTransitionStep"/>. When the reserved <see cref="ActivityConventions.FailedEvent"/>
/// arrives for an entity whose current state has no domain transition handling it, the entity is
/// marked <see cref="EntityStatus.Failed"/> (seq-fenced write + log) instead of silently no-op'ing --
/// a dead activity becomes a visible terminal state instead of a silently-stuck entity. A NORMAL
/// unmatched event (anything other than the reserved event) must still hit the pre-existing no-op
/// unchanged -- <see cref="Normal_unmatched_event_still_no_ops"/> is the regression guard for that.
/// </summary>
public abstract class ActivityFailureMarkTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    /// <summary>"build" (the fixture's non-terminal, non-deadline activity state) re-launches on
    /// re-entry even when the transition is the new Failed-mark path (EnterStateStep does not
    /// distinguish it) -- a no-op double keeps that side effect harmless for this test.</summary>
    private sealed class NoopActivityLauncher : IActivityLauncher
    {
        public Task Launch(string activityId, EntityInstance entity) => Task.CompletedTask;
    }

    /// <summary>Counts <see cref="Launch"/> calls -- the no-relaunch guard's observable: after the
    /// fix, entering the Failed-mark branch must leave <c>PostWriteSeq</c> unset so
    /// <see cref="EnterStateStep"/> no-ops instead of re-launching the failed state's activity.</summary>
    private sealed class RecordingActivityLauncher : IActivityLauncher
    {
        private int _launchCount;
        public int LaunchCount => _launchCount;

        public Task Launch(string activityId, EntityInstance entity)
        {
            System.Threading.Interlocked.Increment(ref _launchCount);
            return Task.CompletedTask;
        }
    }

    private static ServiceProvider BuildHost(
        IStatechartBackend backend, string json, IPathBinder binder, IActivityLauncher launcher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        backend.AddPersistence(services, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(TestCatalog.Over(json));
        services.AddSingleton(binder);
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton(launcher);
        // Lock DISTRIBUTION is not under test here (mirrors DispatcherEpochTests) -- an in-process
        // double is enough for a single-dispatcher, single-process test.
        services.AddSingleton<IEntityLock, InMemoryEntityLock>();
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        // The footgun (Task 4 of the durability plan): every hand-built, DI-dependent step type
        // TransitionWorkflow references MUST be registered explicitly, or workflow-core silently
        // stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private async Task<(ServiceProvider Provider, IWorkflowHost Host, IStatechartDispatcher Dispatcher)> StartHostAsync(
        IActivityLauncher? launcher = null)
    {
        var backend = NewBackend();

        var json = await File.ReadAllTextAsync(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        var provider = BuildHost(backend, json, binder, launcher ?? new NoopActivityLauncher());

        await backend.InitializeSchema(provider);

        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        registry.RegisterWorkflow(TransitionWorkflow.Build());

        var host = provider.GetRequiredService<IWorkflowHost>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();
        host.Start();

        return (provider, host, dispatcher);
    }

    private static void Seed(ServiceProvider provider, string id, string state, EntityStatus status, long seq)
    {
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        store.Create(new EntityInstance
        {
            Id = id,
            EntityType = "feature",
            DefinitionId = "test-def",
            DefinitionVersion = 1,
            State = state,
            Status = status,
            Data = new JsonObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
            Seq = seq,
            CreatedUtc = DateTime.UtcNow,
        });
    }

    private static EntityInstance Load(ServiceProvider provider, string id)
    {
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        return store.Load(id)!;
    }

    private static IReadOnlyList<TransitionRecord> Log(ServiceProvider provider, string id)
    {
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        return store.Log(id);
    }

    [Fact]
    public async Task Reserved_activity_failed_with_no_transition_marks_entity_Failed()
    {
        var (provider, host, dispatcher) = await StartHostAsync();
        using (provider)
        {
            try
            {
                // "build" (feature.statechart.json) has no activity.failed edge -- the "no domain
                // transition" case. Seeded at Seq=1 and armed at 1, so the dispatcher's epoch gate
                // passes and the transition is attempted (and resolves to null).
                Seed(provider, "e1", "build", EntityStatus.InProgress, seq: 1);

                var outcome = await dispatcher.Dispatch("e1", new StateEvent(ActivityConventions.FailedEvent, ArmedSeq: 1));

                outcome.Should().Be(
                    DispatchOutcome.Failed,
                    "this is the one outcome whose span tag is deliberately indistinguishable from "
                    + "Transitioned, so the returned value is the only signal that would catch "
                    + "ApplyTransitionStep stamping the wrong one");

                var e = Load(provider, "e1");
                e.Status.Should().Be(EntityStatus.Failed);
                e.Seq.Should().Be(2);
                Log(provider, "e1").Should().ContainSingle(r =>
                    r.Event == ActivityConventions.FailedEvent && r.From == "build" && r.To == "build");
            }
            finally
            {
                host.Stop();
            }
        }
    }

    [Fact]
    public async Task Normal_unmatched_event_still_no_ops()
    {
        var (provider, host, dispatcher) = await StartHostAsync();
        using (provider)
        {
            try
            {
                Seed(provider, "e2", "build", EntityStatus.InProgress, seq: 1);

                // No ArmedSeq -> not gated by the epoch check; resolves to no transition in "build"
                // and must still hit the pre-existing unhandled-event no-op: no write, no advance.
                await dispatcher.Dispatch("e2", new StateEvent("bogus.event"));

                var e = Load(provider, "e2");
                e.Status.Should().Be(EntityStatus.InProgress);
                e.Seq.Should().Be(1);
                Log(provider, "e2").Should().BeEmpty();
            }
            finally
            {
                host.Stop();
            }
        }
    }

    [Fact]
    public async Task Reserved_activity_failed_does_not_relaunch_the_failed_states_activity()
    {
        var launcher = new RecordingActivityLauncher();
        var (provider, host, dispatcher) = await StartHostAsync(launcher);
        using (provider)
        {
            try
            {
                // "build" HAS an activity (build-wf) and no activity.failed edge -- exactly the shape
                // where EnterStateStep would re-launch on re-entry if PostWriteSeq were left set
                // (nothing new was ENTERED; the entity stays in the state it failed in).
                Seed(provider, "e3", "build", EntityStatus.InProgress, seq: 1);

                await dispatcher.Dispatch("e3", new StateEvent(ActivityConventions.FailedEvent, ArmedSeq: 1));

                var e = Load(provider, "e3");
                e.Status.Should().Be(EntityStatus.Failed);
                e.Seq.Should().Be(2);

                // The no-relaunch guard: EnterStateStep must not fire (PostWriteSeq is left unset by
                // the Failed-mark branch), so the recording launcher must record zero launches -- not
                // an internal counter on the production step, but the launcher's own observable call
                // count, mirroring this repo's "assert observable behavior" rule.
                launcher.LaunchCount.Should().Be(0);
            }
            finally
            {
                host.Stop();
            }
        }
    }
}

public class PostgresActivityFailureMarkTests : ActivityFailureMarkTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresActivityFailureMarkTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

public class MongoActivityFailureMarkTests : ActivityFailureMarkTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoActivityFailureMarkTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
