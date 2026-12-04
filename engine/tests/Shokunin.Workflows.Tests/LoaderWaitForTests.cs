using System;
using System.Threading.Tasks;
using FluentAssertions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Task 3 of the kata-orchestration-spine: proves the `waitFor` shape (<see cref="Loading.Shapes.WaitForStrategy"/>)
/// is authorable from JSON and, exercised through <see cref="ShokuninDefinitionLoader.Load"/> (not a
/// hand-built <see cref="WorkflowDefinition"/> like <see cref="EventWaitStepTests"/>), actually parks
/// on the named external event keyed by a runtime-bound JSONPath read from Data, and resumes with the
/// published event payload landed at <c>outputPath</c>.
/// </summary>
public class LoaderWaitForTests
{
    private const string Json = """
    {
      "id": "loader-waitfor",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "seed", "stepType": "SetKey", "outputPath": "$.kata", "next": "wait" },
        { "id": "wait", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "$.kata.correlationKey" }, "outputPath": "$.outcome", "next": "done" },
        { "id": "done", "stepType": "MarkDone", "outputPath": "$.done" }
      ]
    }
    """;

    /// <summary>Writes a constant correlation key to <c>$.kata</c> -- mirrors <c>LoaderLeafTests</c>'
    /// plain <see cref="SchemaStep{TIn,TOut}"/> test doubles (whole-document bind, no ctor deps).</summary>
    public sealed class SetKeyStep : SchemaStep<JsonObject, SetKeyStep.Out>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("SetKeyStep", "Test step SetKeyStep.", "Test");

        // [JsonProperty] pins the serialized key to lowercase "correlationKey" -- SchemaStep's
        // WriteOutput uses JsonNode.FromObject with no camelCase resolver, so a bare record property
        // would otherwise serialize PascalCase ("CorrelationKey"), which would not match the JSON
        // fixture's "$.kata.correlationKey" waitFor key path.
        public sealed record Out(string CorrelationKey);

        protected override Task<Out> Execute(JsonObject input, IStepExecutionContext ctx) =>
            Task.FromResult(new Out("c-42"));
    }

    /// <summary>Marks completion at <c>$.done</c> -- mirrors <c>TimerDurabilityTests.MarkAfterStep</c>.</summary>
    public sealed class MarkDoneStep : SchemaStep<JsonObject, bool>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkDoneStep", "Test step MarkDoneStep.", "Test");

        protected override Task<bool> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult(true);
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

    [Fact]
    public async Task WaitFor_step_parks_then_resumes_with_event_key_bound_from_data()
    {
        var (provider, loader) = TimerTestHarness.BuildInMemoryHost(
            new ServiceCollection(),
            ("SetKey", typeof(SetKeyStep)),
            ("MarkDone", typeof(MarkDoneStep)));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        workflowRegistry.RegisterWorkflow(loader.Load(Json));
        host.Start();
        try
        {
            var id = await host.StartWorkflow("loader-waitfor", new JsonObject());

            // Parks: $.kata.correlationKey is set, $.outcome not yet.
            var parked = await WaitUntil(persistence, id, d => d["kata"]?["correlationKey"] != null, TimeSpan.FromSeconds(5));
            ((JsonObject)parked.Data)["outcome"].Should().BeNull();

            // The key the loader bound must match what the seed step wrote.
            await host.PublishEvent("kata.done", "c-42", new JsonObject { ["severity"] = "low" });

            var done = await WaitForCompletionOrTimeout(persistence, id, TimeSpan.FromSeconds(10));
            done.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)done.Data)["outcome"]!["severity"]!.GetValue<string>().Should().Be("low");
            ((JsonObject)done.Data)["done"].Should().NotBeNull();
        }
        finally { host.Stop(); }
    }

    [Fact]
    public void WaitFor_step_with_outcomes_fails_fast_at_load()
    {
        const string json = """
        {
          "id": "loader-waitfor-bad-outcomes",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "wait", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "corr-1" },
              "outcomes": { "low": "done" } },
            { "id": "done", "stepType": "MarkDone" }
          ]
        }
        """;

        var loader = TimerTestHarness.BuildLoader();

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*waitFor step 'wait'*outcomes*");
    }

    [Fact]
    public void WaitFor_step_with_do_fails_fast_at_load()
    {
        const string json = """
        {
          "id": "loader-waitfor-bad-do",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "wait", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "corr-1" },
              "do": [ { "id": "inner", "stepType": "noop" } ] }
          ]
        }
        """;

        var loader = TimerTestHarness.BuildLoader();

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*waitFor step 'wait'*'do' body*");
    }
}
