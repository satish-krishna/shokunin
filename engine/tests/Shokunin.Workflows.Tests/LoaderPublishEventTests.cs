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
/// Task 3 of the statechart-durability plan: proves the `publishEvent` shape
/// (<see cref="Loading.Shapes.PublishEventStrategy"/>) is authorable from JSON and, exercised through
/// <see cref="ShokuninDefinitionLoader.Load"/>, actually calls <see cref="IWorkflowHost.PublishEvent"/>
/// with the bound event name/key and the payload selected out of the emitting workflow's own Data --
/// resuming a SEPARATE workflow parked on <see cref="Loading.Shapes.WaitForStrategy"/>'s `waitFor` leaf
/// for the same event/key. Mirrors <see cref="LoaderWaitForTests"/>'s in-memory host and polling
/// helpers.
/// </summary>
public class LoaderPublishEventTests
{
    private const string WaiterJson = """
    {
      "id": "loader-publish-waiter",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "wait", "stepType": "noop", "waitFor": { "event": "e1", "key": "k1" }, "outputPath": "$.got" }
      ]
    }
    """;

    private const string EmitterJson = """
    {
      "id": "loader-publish-emitter",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "emit", "stepType": "noop", "publishEvent": { "event": "e1", "key": "k1", "payload": "$.body" } }
      ]
    }
    """;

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
    public async Task PublishEvent_step_emits_the_event_that_resumes_a_parked_waitFor()
    {
        var services = new ServiceCollection();
        services.AddTransient<PublishEventStep>();
        var (provider, loader) = TimerTestHarness.BuildInMemoryHost(services);
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        workflowRegistry.RegisterWorkflow(loader.Load(WaiterJson));
        workflowRegistry.RegisterWorkflow(loader.Load(EmitterJson));
        host.Start();
        try
        {
            var waiterId = await host.StartWorkflow("loader-publish-waiter", new JsonObject());

            // The emitter is a SEPARATE workflow instance: its own Data seeds the payload the
            // PublishEventStep reads at $.body and forwards as the published event's payload.
            var emitterData = new JsonObject { ["body"] = new JsonObject { ["ok"] = true } };
            await host.StartWorkflow("loader-publish-emitter", emitterData);

            var waiterDone = await WaitForCompletionOrTimeout(persistence, waiterId, TimeSpan.FromSeconds(10));
            waiterDone.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)waiterDone.Data)["got"]!["ok"]!.GetValue<bool>().Should().BeTrue();
        }
        finally { host.Stop(); }
    }

    [Fact]
    public void PublishEvent_step_with_outcomes_fails_fast_at_load()
    {
        const string json = """
        {
          "id": "loader-publish-bad-outcomes",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "emit", "stepType": "noop", "publishEvent": { "event": "e1", "key": "k1" },
              "outcomes": { "low": "done" } },
            { "id": "done", "stepType": "noop" }
          ]
        }
        """;

        var loader = TimerTestHarness.BuildLoader();

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*publishEvent step 'emit'*outcomes*");
    }

    [Fact]
    public void PublishEvent_step_with_do_fails_fast_at_load()
    {
        const string json = """
        {
          "id": "loader-publish-bad-do",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "emit", "stepType": "noop", "publishEvent": { "event": "e1", "key": "k1" },
              "do": [ { "id": "inner", "stepType": "noop" } ] }
          ]
        }
        """;

        var loader = TimerTestHarness.BuildLoader();

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*publishEvent step 'emit'*'do' body*");
    }
}
