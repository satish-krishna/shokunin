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
/// Tests for <see cref="ShokuninDefinitionLoader"/>'s <c>recur</c> container shape (Task 5 of the
/// timer-primitives port): a stock <see cref="WorkflowCore.Primitives.Recur"/>
/// <see cref="WorkflowStep{TStepBody}"/> whose <c>Interval</c> is wired via
/// <see cref="IntervalBinding"/> (the same literal-or-binder-path mechanism <c>LoaderDelayTests</c>
/// proves for <c>Delay.Period</c>) and whose <c>StopCondition</c> is wired via
/// <see cref="PredicateCondition"/> (the same mechanism <c>LoaderWhileTests</c> proves for
/// <c>While.Condition</c>). Covers load-time validation (missing <c>every</c>/<c>until</c>, empty
/// <c>do</c>, "not a branch point", body-routing-boundary fail-fast in both directions -- modeled on
/// <c>LoaderForeachValidationTests</c>) and the iterate-and-stop behavior end to end, driven through
/// <see cref="ShokuninDefinitionLoader.Load"/> (not a hand-built <see cref="WorkflowDefinition"/>,
/// unlike the throwaway <c>SpikeTimerPrimitivesTests.Recur_iterates_and_stops_when_stopcondition_flips</c>
/// this mirrors).
/// </summary>
public class LoaderRecurTests
{
    [Fact]
    public void Recur_missing_every_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "r", "stepType": "noop", "recur": { "until": "$.done" },
            "do": [ { "id": "b", "stepType": "noop" } ] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*every*");
    }

    [Fact]
    public void Recur_missing_until_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01" },
            "do": [ { "id": "b", "stepType": "noop" } ] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*until*");
    }

    [Fact]
    public void Recur_with_empty_do_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01", "until": "$.done" }, "do": [] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Recur_with_outcomes_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01", "until": "$.done" },
            "do": [ { "id": "b", "stepType": "noop" } ], "outcomes": { "a": "x" }, "outcomeFrom": "$.k" },
          { "id": "x", "stepType": "noop" } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*not a branch*");
    }

    // ------------------------------------------------------------------------------------------
    // Silent-no-op guard (mirrors LoaderForeachValidationTests.Rejects_body_step_with_outputPath):
    // SchemaStep.WriteOutput short-circuits on OutputMode.Discarded BEFORE ever consulting
    // OutputPath, so a recur body step declaring outputPath would otherwise parse cleanly and just
    // silently never write back -- exactly the silent-failure shape this codebase forbids.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Recur_body_step_with_outputPath_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01", "until": "$.done" },
            "do": [ { "id": "b", "stepType": "noop", "outputPath": "$.x" } ] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*outputPath*");
    }

    // ------------------------------------------------------------------------------------------
    // Body-routing boundary (mirrors LoaderForeachValidationTests' pair of tests): a recur body
    // step's routing must stay inside its own `do` list, in both directions.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Recur_body_next_pointing_outside_its_do_list_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01", "until": "$.done" },
            "do": [ { "id": "b", "stepType": "noop", "next": "after" } ] },
          { "id": "after", "stepType": "noop" } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*'b'*next*'after'*same*do*");
    }

    [Fact]
    public void Recur_top_level_next_targeting_a_body_step_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "before", "stepType": "noop", "next": "b" },
          { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01", "until": "$.done" },
            "do": [ { "id": "b", "stepType": "noop" } ] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'before'*next*'b'*recur body step*");
    }

    // ------------------------------------------------------------------------------------------
    // Behavioral: iterate-and-stop, in-process, driven through the loader (mirrors the spike's
    // Recur_iterates_and_stops_when_stopcondition_flips).
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Recur_iterates_and_stops_when_stopcondition_flips()
    {
        const string json = """
        {
          "id": "wf-recur-stop", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01", "until": "$.done" },
              "do": [ { "id": "inc", "stepType": "IncrementCountStep" } ] }
          ]
        }
        """;

        var services = new ServiceCollection();
        services.AddLogging();
        var (provider, loader) = TimerTestHarness.BuildInMemoryHost(
            services, ("IncrementCountStep", typeof(IncrementRecurCountStep)));
        var definition = loader.Load(json);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            // Seed MUST include "done": false -- PredicateCondition.ToBool throws on a non-boolean
            // (including an absent/null) resolution, and StopCondition is evaluated BEFORE the body
            // has run even once.
            var seed = new JsonObject { ["count"] = 0, ["done"] = false };
            var wfId = await host.StartWorkflow("wf-recur-stop", seed);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(15));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            var data = (JsonObject)instance.Data;
            data["count"]!.GetValue<int>().Should().Be(3, "the body must run exactly 3 times before StopCondition flips true");
            data["done"]!.GetValue<bool>().Should().BeTrue();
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
/// A Data-mutating recur-body step, test-local: whole-document bind (null <c>InputPath</c>), writes
/// directly onto <see cref="IStepExecutionContext.Workflow"/>'s Data rather than returning a DTO for
/// write-back -- mirrors <c>SpikeTimerPrimitivesTests.IncrementCountStep</c>'s raw <c>StepBody</c>
/// shape, generalized here to a <see cref="SchemaStep{TInput,TOutput}"/> so it goes through the
/// loader's normal body-build path (<see cref="RecurStrategy"/> sets <c>OutputMode.Discarded</c> on it
/// -- any DTO this returns is never written back -- so mutating <c>context.Workflow.Data</c> directly,
/// exactly like the while-loop counterpart's data-mutating body, is how the loop makes progress toward
/// <c>until</c>).
/// </summary>
public sealed class IncrementRecurCountStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("IncrementRecurCountStep", "Test step IncrementRecurCountStep.", "Test");

    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
    {
        var data = (JsonObject)ctx.Workflow.Data;
        var count = (data["count"]?.GetValue<int>() ?? 0) + 1;
        data["count"] = count;
        if (count >= 3)
        {
            data["done"] = true;
        }

        return Task.FromResult(Unit.Value);
    }
}
