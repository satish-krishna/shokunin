using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Persistence.Mongo;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Task 4 of the timer-primitives port: the durability proof that a loader-built <c>delay</c> step
/// (<see cref="Loading.Shapes.DelayStrategy"/>, exercised through
/// <see cref="ShokuninDefinitionLoader.Load"/> -- not a hand-built <see cref="WorkflowDefinition"/>)
/// actually parks in Mongo and resumes correctly across a host process restart. This is the same
/// proof <c>SpikeTimerPrimitivesTests.Delay_parks_in_mongo_and_resumes_after_host_restart</c>
/// established for a hand-built definition (verified green, now superseded here); this permanent
/// test re-derives it end to end through the real JSON loader, so it is evidence about the shipped
/// production path, not just the underlying workflow-core primitive.
/// </summary>
public class TimerDurabilityTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public TimerDurabilityTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Shared harness -- mirrors LoaderLeafTests.BuildHost (Mongo, DI-registered loader) and
    // SpikeTimerPrimitivesTests' WaitUntil/WaitForCompletionOrTimeout polling helpers.
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(MongoFixture fixture, string databaseName)
    {
        ScopedWorkflowDataSerialization.EnsureRegistered();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(options =>
        {
            options.UseMongoDB(fixture.ConnectionString, databaseName);
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["MarkBefore"] = typeof(MarkBeforeStep),
            ["MarkAfter"] = typeof(MarkAfterStep),
            ["noop"] = typeof(NoopStep),
            ["IncrementCount"] = typeof(IncrementCountStep),
            ["MarkScheduled"] = typeof(MarkScheduledBodyStep),
            ["MarkMainContinued"] = typeof(MarkMainContinuedBodyStep),
        }));
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddTransient<MarkBeforeStep>();
        services.AddTransient<MarkAfterStep>();
        services.AddTransient<NoopStep>();
        services.AddTransient<IncrementCountStep>();
        services.AddTransient<MarkScheduledBodyStep>();
        services.AddTransient<MarkMainContinuedBodyStep>();

        return services.BuildServiceProvider();
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string workflowId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(workflowId);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated)
            {
                return instance;
            }
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("Workflow instance was never persisted.");
    }

    private static async Task<WorkflowInstance> WaitUntil(
        IPersistenceProvider persistence, string workflowId, Func<JsonObject, bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(workflowId);
            if (instance.Data is JsonObject data && predicate(data))
            {
                return instance;
            }
            await Task.Delay(100);
        }
        throw new InvalidOperationException(
            $"Workflow '{workflowId}' never reached the expected condition within {timeout}. " +
            $"Last observed Data: {instance?.Data}");
    }

    // ------------------------------------------------------------------------------------------
    // Step bodies for the JSON workflow below -- plain (whole-document-bound) SchemaStep leaves,
    // each writing a single boolean marker at its declared outputPath.
    // ------------------------------------------------------------------------------------------

    public sealed class MarkBeforeStep : SchemaStep<JsonObject, bool>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkBeforeStep", "Test step MarkBeforeStep.", "Test");

        protected override Task<bool> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult(true);
    }

    public sealed class MarkAfterStep : SchemaStep<JsonObject, bool>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkAfterStep", "Test step MarkAfterStep.", "Test");

        protected override Task<bool> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult(true);
    }

    /// <summary>
    /// Task 6's recur-body step: leaf-only, side-effect-only (per <see cref="Loading.Shapes.RecurStrategy"/>'s
    /// Discarded output-mode layering, mutating <see cref="IStepExecutionContext.Workflow"/>'s Data
    /// directly rather than returning a write-back DTO), mirroring
    /// <c>LoaderRecurTests.IncrementRecurCountStep</c> exactly except for the stop threshold (5 here,
    /// so the mid-loop restart window -- wait for count >= 2, then kill the host -- has room to prove
    /// the loop resumes and iterates further rather than merely finishing on the next tick).
    /// </summary>
    public sealed class IncrementCountStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("IncrementCountStep", "Test step IncrementCountStep.", "Test");

        protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
        {
            var data = (JsonObject)ctx.Workflow.Data;
            var count = (data["count"]?.GetValue<int>() ?? 0) + 1;
            data["count"] = count;
            if (count >= 5)
            {
                data["done"] = true;
            }

            return Task.FromResult(Unit.Value);
        }
    }

    [Fact]
    public async Task Delay_parks_in_mongo_and_resumes_after_host_restart()
    {
        const string json = """
        {
          "id": "loader-delay-restart",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "before", "stepType": "MarkBefore", "outputPath": "$.before", "next": "d" },
            { "id": "d", "stepType": "noop", "delay": "00:00:04", "next": "after" },
            { "id": "after", "stepType": "MarkAfter", "outputPath": "$.after" }
          ]
        }
        """;

        var delayPeriod = TimeSpan.FromSeconds(4);
        const string definitionId = "loader-delay-restart";
        const string databaseName = "shokunin_timer_delay_restart";

        string workflowId;
        DateTime startedAt;

        // --- host1: start the workflow, let it park on the delay, then kill the host mid-sleep. ---
        using (var provider1 = BuildHost(_fixture, databaseName))
        {
            var host1 = provider1.GetRequiredService<IWorkflowHost>();
            var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
            var persistence1 = provider1.GetRequiredService<IPersistenceProvider>();
            var loader1 = provider1.GetRequiredService<ShokuninDefinitionLoader>();
            registry1.RegisterWorkflow(loader1.Load(json));

            host1.Start();
            try
            {
                startedAt = DateTime.UtcNow;
                workflowId = await host1.StartWorkflow(definitionId, new JsonObject());

                var parked = await WaitUntil(
                    persistence1, workflowId,
                    data => data["before"]?.GetValue<bool>() == true,
                    TimeSpan.FromSeconds(10));

                // Not complete yet -- parked (Runnable, the delay is a Sleep, not a status), not
                // finished. There is no "Sleeping" WorkflowStatus; a parked instance stays Runnable.
                parked.Status.Should().Be(WorkflowStatus.Runnable);
                ((JsonObject)parked.Data)["after"].Should().BeNull();

                // Give the Delay step's own sleep-persistence a moment to land (the "before" write and
                // the Delay step's Sleep-initiation may be two separate executor iterations) before we
                // simulate process death, so the kill genuinely happens mid-delay, not mid-startup.
                await Task.Delay(500);
            }
            finally
            {
                host1.Stop(); // simulate process death while parked on the delay
            }
        }

        // --- host2: a FRESH host/DI-container against the SAME Mongo database, same definition. ---
        using var provider2 = BuildHost(_fixture, databaseName);
        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        var loader2 = provider2.GetRequiredService<ShokuninDefinitionLoader>();
        registry2.RegisterWorkflow(loader2.Load(json));

        host2.Start();
        try
        {
            var completed = await WaitForCompletionOrTimeout(persistence2, workflowId, TimeSpan.FromSeconds(15));
            var elapsed = DateTime.UtcNow - startedAt;

            completed.Status.Should().Be(WorkflowStatus.Complete);
            var data = (JsonObject)completed.Data;
            data["before"]!.GetValue<bool>().Should().BeTrue();
            data["after"]!.GetValue<bool>().Should().BeTrue();

            // The timer actually waited out its interval -- it didn't fire early just because a fresh
            // host picked the instance back up.
            elapsed.Should().BeGreaterOrEqualTo(delayPeriod);
        }
        finally
        {
            host2.Stop();
        }
    }

    /// <summary>
    /// Task 6 of the timer-primitives port: the same restart-resume durability proof
    /// <see cref="Delay_parks_in_mongo_and_resumes_after_host_restart"/> established for a one-shot
    /// <c>delay</c>, now for a loader-built <c>recur</c> (<see cref="Loading.Shapes.RecurStrategy"/>,
    /// exercised through <see cref="ShokuninDefinitionLoader.Load"/>) -- proving the loop's
    /// inter-iteration parked sleep survives a host process death MID-LOOP (not just before the first
    /// iteration or after the last), and that a fresh host resumes the SAME iteration count and drives
    /// the loop to completion on its own <c>until</c> condition rather than restarting from zero or
    /// stalling forever.
    /// </summary>
    [Fact]
    public async Task Recur_survives_host_restart_and_still_stops()
    {
        const string json = """
        {
          "id": "loader-recur-restart",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01", "until": "$.done" },
              "do": [ { "id": "inc", "stepType": "IncrementCount" } ] }
          ]
        }
        """;

        const string definitionId = "loader-recur-restart";
        const string databaseName = "shokunin_timer_recur_restart";

        string workflowId;

        // --- host1: start the workflow, let it iterate at least twice (proving it is parked BETWEEN
        // iterations, not just before the first one), then kill the host mid-loop. ---
        using (var provider1 = BuildHost(_fixture, databaseName))
        {
            var host1 = provider1.GetRequiredService<IWorkflowHost>();
            var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
            var persistence1 = provider1.GetRequiredService<IPersistenceProvider>();
            var loader1 = provider1.GetRequiredService<ShokuninDefinitionLoader>();
            registry1.RegisterWorkflow(loader1.Load(json));

            host1.Start();
            try
            {
                // Seed MUST include "done": false -- PredicateCondition.ToBool throws on a non-boolean
                // (including an absent/null) resolution, and Recur's StopCondition is evaluated BEFORE
                // the body has run even once, i.e. on the very first pass. Without this seed, workflow
                // startup itself throws before the loop ever gets a chance to iterate. (Same trap
                // LoaderRecurTests.Recur_iterates_and_stops_when_stopcondition_flips documents.)
                var seed = new JsonObject { ["count"] = 0, ["done"] = false };
                workflowId = await host1.StartWorkflow(definitionId, seed);

                var midLoop = await WaitUntil(
                    persistence1, workflowId,
                    data => (data["count"]?.GetValue<int>() ?? 0) >= 2,
                    TimeSpan.FromSeconds(10));

                // Parked BETWEEN iterations -- Runnable (there is no "Sleeping" WorkflowStatus; a
                // parked recur, like a parked delay, stays Runnable while it sleeps out its interval),
                // not yet done, and short of the stop threshold.
                midLoop.Status.Should().Be(WorkflowStatus.Runnable);
                ((JsonObject)midLoop.Data)["done"]!.GetValue<bool>().Should().BeFalse();
                ((JsonObject)midLoop.Data)["count"]!.GetValue<int>().Should().BeLessThan(5);

                // Give the just-completed iteration's own sleep-persistence a moment to land before we
                // simulate process death, so the kill genuinely happens mid-park, not mid-iteration.
                await Task.Delay(500);
            }
            finally
            {
                host1.Stop(); // simulate process death while parked between recur iterations
            }
        }

        // --- host2: a FRESH host/DI-container against the SAME Mongo database, same definition. ---
        using var provider2 = BuildHost(_fixture, databaseName);
        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        var loader2 = provider2.GetRequiredService<ShokuninDefinitionLoader>();
        registry2.RegisterWorkflow(loader2.Load(json));

        host2.Start();
        try
        {
            // Up to 5 iterations at ~1s each (some already elapsed pre-restart) plus the restart gap.
            var completed = await WaitForCompletionOrTimeout(persistence2, workflowId, TimeSpan.FromSeconds(20));

            completed.Status.Should().Be(WorkflowStatus.Complete);
            var data = (JsonObject)completed.Data;
            data["count"]!.GetValue<int>().Should().Be(5, "the loop must resume where it parked and keep iterating to the stop threshold, not restart from zero or stall");
            data["done"]!.GetValue<bool>().Should().BeTrue();
        }
        finally
        {
            host2.Stop();
        }
    }

    /// <summary>
    /// Task 8b of the timer-primitives port: the SAME restart-resume durability proof
    /// <see cref="Recur_survives_host_restart_and_still_stops"/> established for a loader-built
    /// <c>recur</c>, now for a loader-built <c>schedule</c> (<see cref="Loading.Shapes.ScheduleStrategy"/>,
    /// exercised through <see cref="ShokuninDefinitionLoader.Load"/>) -- re-deriving
    /// <c>ScheduleFanoutProofTests.Schedule_fanout_deferred_block_survives_host_restart</c>'s (Task 7)
    /// hand-built-definition proof end to end through the real JSON loader: the deferred block's parked
    /// sleep survives a host process death WHILE THE MAIN FLOW HAS ALREADY COMPLETED PAST IT (not
    /// merely "before the interval elapses" -- proving the detached branch is not just concurrent but
    /// genuinely independent of the main flow's own lifecycle), and a fresh host resumes it and still
    /// fires it after its full interval, without weakening any of Task 7's assertions.
    /// </summary>
    [Fact]
    public async Task Schedule_fanout_deferred_block_survives_host_restart()
    {
        const string json = """
        {
          "id": "loader-schedule-restart", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "s", "stepType": "noop", "schedule": "00:00:05", "next": "main",
              "do": [ { "id": "mark", "stepType": "MarkScheduled" } ] },
            { "id": "main", "stepType": "MarkMainContinued" }
          ]
        }
        """;

        var interval = TimeSpan.FromSeconds(5);
        const string definitionId = "loader-schedule-restart";
        const string databaseName = "shokunin_timer_schedule_restart";

        string workflowId;
        DateTime startedAt;

        // --- host1: start the workflow, let the main branch continue (and the whole instance
        // therefore already reach Complete-except-for-the-parked-branch) while the schedule branch
        // parks, then kill the host well before the interval elapses. ---
        using (var provider1 = BuildHost(_fixture, databaseName))
        {
            var host1 = provider1.GetRequiredService<IWorkflowHost>();
            var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
            var persistence1 = provider1.GetRequiredService<IPersistenceProvider>();
            var loader1 = provider1.GetRequiredService<ShokuninDefinitionLoader>();
            registry1.RegisterWorkflow(loader1.Load(json));

            host1.Start();
            try
            {
                startedAt = DateTime.UtcNow;
                workflowId = await host1.StartWorkflow(definitionId, new JsonObject());

                // The main branch must continue essentially immediately -- confirms detachment holds
                // on the Mongo-backed host too, not just in-memory (LoaderScheduleTests' in-process
                // proof).
                var afterMain = await WaitUntil(
                    persistence1, workflowId,
                    data => data["mainContinued"]?.GetValue<bool>() == true,
                    TimeSpan.FromSeconds(10));
                var mainContinuedElapsed = DateTime.UtcNow - startedAt;
                mainContinuedElapsed.Should().BeLessThan(
                    TimeSpan.FromSeconds(2), "main branch must continue immediately, well inside the 5s interval");

                // Not scheduled yet -- parked on the schedule branch. The instance itself may already
                // show Runnable-with-no-more-work-on-the-main-branch (its OWN pointer on the "main"
                // step has already run to completion); what matters is the whole INSTANCE has not yet
                // reached Complete, because the schedule branch's pointer is still parked.
                ((JsonObject)afterMain.Data)["scheduled"].Should().BeNull();
                afterMain.Status.Should().Be(WorkflowStatus.Runnable);

                // Give the Schedule step's own sleep-persistence a moment to land before simulating
                // process death, so the kill genuinely happens mid-park, not mid-startup.
                await Task.Delay(500);
            }
            finally
            {
                host1.Stop(); // simulate process death while the schedule branch is parked
            }
        }

        // --- host2: a FRESH host/DI-container against the SAME Mongo database, same definition. ---
        using var provider2 = BuildHost(_fixture, databaseName);
        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        var loader2 = provider2.GetRequiredService<ShokuninDefinitionLoader>();
        registry2.RegisterWorkflow(loader2.Load(json));

        host2.Start();
        try
        {
            var completed = await WaitForCompletionOrTimeout(persistence2, workflowId, TimeSpan.FromSeconds(20));
            var elapsed = DateTime.UtcNow - startedAt;

            completed.Status.Should().Be(WorkflowStatus.Complete);
            var data = (JsonObject)completed.Data;
            data["mainContinued"]!.GetValue<bool>().Should().BeTrue();
            data["scheduled"]!.GetValue<bool>().Should().BeTrue();

            // The timer actually waited out its full interval across the restart -- it didn't fire
            // early just because a fresh host picked the instance back up.
            elapsed.Should().BeGreaterOrEqualTo(interval);
        }
        finally
        {
            host2.Stop();
        }
    }
}
