using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Tests for <see cref="ShokuninDefinitionLoader"/>'s <c>schedule</c> container shape (Task 8b of
/// the timer-primitives port): a fire-and-forget deferred block. Unlike every other container shape
/// (<c>foreach</c>/<c>if</c>/<c>while</c>/<c>recur</c>), a <c>schedule</c> step FORKS -- the main flow
/// proceeds to <c>next</c> immediately, as a SIBLING fan-out branch (the same
/// <c>WorkflowStep&lt;Sequence&gt;</c> mechanism <c>ParallelStrategy</c> uses), while the
/// <c>WorkflowCore.Primitives.Schedule</c> block wrapping <c>do</c> runs detached, parked for its own
/// interval, on its own branch. This is the exact shape
/// <c>ScheduleFanoutProofTests</c> (Task 7) proved GREEN on Mongo (both detached and durable); this
/// suite proves the SAME shape end to end through the real JSON loader.
/// </summary>
public class LoaderScheduleTests
{
    [Fact]
    public void Schedule_empty_interval_is_rejected()
    {
        // `schedule` presence alone is the shape marker (like `recur`/`delay`), so "missing" can only
        // be expressed as an empty string here -- omitting the field entirely means Handles() is false
        // and the step falls through to the plain SchemaStepStrategy fallback instead.
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "s", "stepType": "noop", "schedule": "",
            "do": [ { "id": "b", "stepType": "noop" } ] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*empty*schedule*interval*");
    }

    [Fact]
    public void Schedule_with_empty_do_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "s", "stepType": "noop", "schedule": "00:00:01", "do": [] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Schedule_with_outcomes_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "s", "stepType": "noop", "schedule": "00:00:01",
            "do": [ { "id": "b", "stepType": "noop" } ], "outcomes": { "a": "x" }, "outcomeFrom": "$.k" },
          { "id": "x", "stepType": "noop" } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*not a branch*");
    }

    // ------------------------------------------------------------------------------------------
    // Silent-no-op guard (mirrors LoaderRecurTests.Recur_body_step_with_outputPath_is_rejected):
    // SchemaStep.WriteOutput short-circuits on OutputMode.Discarded BEFORE ever consulting
    // OutputPath, so a schedule body step declaring outputPath would otherwise parse cleanly and just
    // silently never write back -- exactly the silent-failure shape this codebase forbids.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Schedule_body_step_with_outputPath_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "s", "stepType": "noop", "schedule": "00:00:01",
            "do": [ { "id": "b", "stepType": "noop", "outputPath": "$.x" } ] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*outputPath*");
    }

    // ------------------------------------------------------------------------------------------
    // Body-routing boundary (mirrors LoaderRecurTests' pair of tests): a schedule body step's
    // routing must stay inside its own `do` list, in both directions.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Schedule_body_next_pointing_outside_its_do_list_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "s", "stepType": "noop", "schedule": "00:00:01",
            "do": [ { "id": "b", "stepType": "noop", "next": "after" } ] },
          { "id": "after", "stepType": "noop" } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*'b'*next*'after'*same*do*");
    }

    [Fact]
    public void Schedule_top_level_next_targeting_a_body_step_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "before", "stepType": "noop", "next": "b" },
          { "id": "s", "stepType": "noop", "schedule": "00:00:01",
            "do": [ { "id": "b", "stepType": "noop" } ] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'before'*next*'b'*schedule body step*");
    }

    // ------------------------------------------------------------------------------------------
    // Behavioral: detached fan-out, in-process, driven through the loader (mirrors
    // ScheduleFanoutProofTests.Schedule_fanout_lets_main_flow_continue_immediately, Task 7's proof --
    // this is the same shape, exercised via ShokuninDefinitionLoader.Load instead of a hand-built
    // WorkflowDefinition).
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Schedule_fanout_lets_main_flow_continue_before_the_interval_elapses()
    {
        const string json = """
        {
          "id": "wf-schedule-fanout", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "s", "stepType": "noop", "schedule": "00:00:02", "next": "main",
              "do": [ { "id": "mark", "stepType": "MarkScheduled" } ] },
            { "id": "main", "stepType": "MarkMainContinued" }
          ]
        }
        """;

        var services = new ServiceCollection();
        services.AddLogging();
        var (provider, loader) = TimerTestHarness.BuildInMemoryHost(
            services,
            ("MarkScheduled", typeof(MarkScheduledBodyStep)),
            ("MarkMainContinued", typeof(MarkMainContinuedBodyStep)));
        var definition = loader.Load(json);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var startedAt = DateTime.UtcNow;
            var workflowId = await host.StartWorkflow("wf-schedule-fanout", new JsonObject());

            TimeSpan? mainContinuedAt = null;
            TimeSpan? scheduledAt = null;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && (mainContinuedAt is null || scheduledAt is null))
            {
                var snapshot = await persistence.GetWorkflowInstance(workflowId);
                var data = (JsonObject)snapshot.Data;
                if (mainContinuedAt is null && data["mainContinued"]?.GetValue<bool>() == true)
                {
                    mainContinuedAt = DateTime.UtcNow - startedAt;
                }
                if (scheduledAt is null && data["scheduled"]?.GetValue<bool>() == true)
                {
                    scheduledAt = DateTime.UtcNow - startedAt;
                }
                await Task.Delay(50);
            }

            var completed = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            completed.Status.Should().Be(WorkflowStatus.Complete);

            mainContinuedAt.Should().NotBeNull("mainContinued must eventually be set");
            scheduledAt.Should().NotBeNull("scheduled must eventually be set");

            // DETACHED: the main flow (routed to `next`) is a sibling fan-out branch, never downstream
            // of the deferred block -- it must not wait on the schedule interval at all.
            mainContinuedAt!.Value.Should().BeLessThan(
                TimeSpan.FromSeconds(1),
                "the main continuation is a sibling fan-out branch, not downstream of schedule, so it must not wait on the interval");
            scheduledAt!.Value.Should().BeGreaterOrEqualTo(
                TimeSpan.FromSeconds(2), "the scheduled block must not fire before its own interval");
        }
        finally
        {
            host.Stop();
        }
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string id, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(id);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated)
            {
                return instance;
            }

            await Task.Delay(100);
        }

        return instance ?? throw new InvalidOperationException("never persisted");
    }
}

/// <summary>
/// The deferred-block body step for <see cref="LoaderScheduleTests.Schedule_fanout_lets_main_flow_continue_before_the_interval_elapses"/>
/// -- whole-document bind, side-effect-only (mirrors <c>ScheduleFanoutProofTests.MarkScheduledStep</c>,
/// generalized to a <see cref="SchemaStep{TInput,TOutput}"/> so it goes through the loader's normal
/// body-build path; <see cref="Loading.Shapes.ScheduleStrategy"/> sets <c>OutputMode.Discarded</c> on
/// it, so mutating <see cref="IStepExecutionContext.Workflow"/>'s Data directly, rather than returning
/// a write-back DTO, is how it records having run).
/// </summary>
public sealed class MarkScheduledBodyStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkScheduledBodyStep", "Test step MarkScheduledBodyStep.", "Test");

    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
    {
        ((JsonObject)ctx.Workflow.Data)["scheduled"] = true;
        return Task.FromResult(Unit.Value);
    }
}

/// <summary>The `next` (main-continuation) step -- a plain leaf, whole-document bind.</summary>
public sealed class MarkMainContinuedBodyStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkMainContinuedBodyStep", "Test step MarkMainContinuedBodyStep.", "Test");

    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
    {
        ((JsonObject)ctx.Workflow.Data)["mainContinued"] = true;
        return Task.FromResult(Unit.Value);
    }
}
