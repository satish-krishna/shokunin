using System;
using System.IO;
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
/// Task 9 of the statechart-durability plan -- the HITL (human-in-the-loop) gate: a human-gated
/// state (<c>feature.statechart.json</c>'s <c>plan</c>, which declares no <c>activity</c>) parks the
/// entity at <see cref="EntityStatus.WaitingOnHuman"/> with NO in-flight transition workflow -- the
/// transition that seeded the entity already completed. "Resume" is a fresh
/// <see cref="StatechartDispatcher.Dispatch"/> call, on a brand-new host, applying the human's
/// decision event and recording the actor. Unlike <c>TransitionCrashRecoveryTests</c> (Task 8) there
/// is no in-flight step to crash mid-transition, so <c>host1.Stop()</c> here is CLEAN -- proving the
/// durability claim is just "the entity is a Postgres row" plus "a fresh host can dispatch into it",
/// not anything workflow-core-instance-shaped.
/// </summary>
public abstract class HitlResumeTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    /// <summary>Does nothing. <c>plan</c> has no activity, so <c>Create</c> never launches one; once
    /// the decision event lands the entity moves into <c>build</c>, which DOES declare an activity
    /// (<c>build-wf</c>) -- this double lets that launch happen without chaining any further events,
    /// mirroring <c>DispatcherEpochTests</c>' single-hop-per-assertion convention.</summary>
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
    public async Task Human_gated_entity_parks_on_host1_and_resumes_on_the_decision_event_on_a_fresh_host2()
    {
        var backend = NewBackend();

        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var binder = new BinderRegistry().Resolve("jmespath");

        // --- host1: create the entity. "plan" has no activity, so Create's single write parks it
        // directly at WaitingOnHuman -- there is no transition workflow in flight to crash or
        // recover, just a durable row. ---
        var provider1 = BuildHost(backend, json, binder);

        await backend.InitializeSchema(provider1);

        var host1 = provider1.GetRequiredService<IWorkflowHost>();
        var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
        var dispatcher1 = provider1.GetRequiredService<IStatechartDispatcher>();

        registry1.RegisterWorkflow(TransitionWorkflow.Build());

        host1.Start();

        await dispatcher1.Create("f1", TestCatalog.DefinitionId, TestCatalog.Version, new JsonObject { ["title"] = "SSO login", ["riskLevel"] = "high" });

        using (var checkScope = provider1.CreateScope())
        {
            var store = checkScope.ServiceProvider.GetRequiredService<IEntityStore>();
            var seeded = store.Load("f1");

            seeded.Should().NotBeNull();
            seeded!.State.Should().Be("plan");
            seeded.Status.Should().Be(EntityStatus.WaitingOnHuman);
            seeded.Seq.Should().Be(0);
            store.Log("f1").Should().BeEmpty();
        }

        // Clean stop: no in-flight step for a parked entity (contrast TransitionCrashRecoveryTests'
        // deliberately-abandoned host1) -- the transition that seeded "f1" already completed.
        host1.Stop();
        provider1.Dispose();

        // --- host2: a FRESH host/DI-container on the SAME Postgres database. Dispatching the human's
        // decision event starts a brand-new TransitionWorkflow instance -- there was nothing parked
        // to "wake up"; the entity row is all the durability there is. ---
        using var provider2 = BuildHost(backend, json, binder);

        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var dispatcher2 = provider2.GetRequiredService<IStatechartDispatcher>();

        registry2.RegisterWorkflow(TransitionWorkflow.Build());

        host2.Start();
        try
        {
            await dispatcher2.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

            // ApplyTransitionStep's write+log is one atomic SaveWithLog commit (Task 8), so polling
            // on entity.State alone is sufficient -- no narrow window between state and log landing.
            EntityInstance? loaded = null;
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(20));
            while (DateTime.UtcNow < deadline)
            {
                using var pollScope = provider2.CreateScope();
                var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
                loaded = store.Load("f1");
                if (loaded is { State: "build" }) break;
                await Task.Delay(200);
            }

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("build");
            loaded.Status.Should().Be(EntityStatus.InProgress);
            loaded.Seq.Should().Be(1);

            using var logScope = provider2.CreateScope();
            var logStore = logScope.ServiceProvider.GetRequiredService<IEntityStore>();
            var log = logStore.Log("f1");

            log.Should().ContainSingle();
            var last = log[^1];
            last.From.Should().Be("plan");
            last.Event.Should().Be("prd.approved");
            last.To.Should().Be("build");
            last.By.Should().Be("user:pm");
        }
        finally
        {
            host2.Stop();
        }
    }
}

public class PostgresHitlResumeTests : HitlResumeTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresHitlResumeTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

public class MongoHitlResumeTests : HitlResumeTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoHitlResumeTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
