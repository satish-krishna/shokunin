using FluentAssertions;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

public class EventWaitStepTests
{
    private static WorkflowDefinition BuildWaitDefinition()
    {
        var definition = new WorkflowDefinition
        {
            Id = "eventwait-inmemory",
            Version = 1,
            DataType = typeof(JsonObject),
        };

        var stepType = typeof(WorkflowStep<>).MakeGenericType(typeof(EventWaitStep));
        var step = (WorkflowStep)Activator.CreateInstance(stepType)!;
        step.Id = 0;
        step.Name = "EventWaitStep";
        step.ExternalId = "EventWaitStep";

        StepInputs.AddConstantInput(step, typeof(EventWaitStep), nameof(EventWaitStep.EventName), "kata.done");
        StepInputs.AddConstantInput(step, typeof(EventWaitStep), nameof(EventWaitStep.EventKey), "corr-1");
        StepInputs.AddConstantInput(step, typeof(EventWaitStep), nameof(EventWaitStep.OutputPath), "$.outcome");

        definition.Steps.Add(step);
        return definition;
    }

    [Fact]
    public async Task Parks_on_event_then_lands_payload_and_completes()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        services.AddTransient<EventWaitStep>();
        var provider = services.BuildServiceProvider();

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var definition = BuildWaitDefinition();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var id = await host.StartWorkflow("eventwait-inmemory", new JsonObject());

            // It must PARK (not complete) until the event is published.
            await Task.Delay(500);
            var parked = await persistence.GetWorkflowInstance(id);
            parked.Status.Should().Be(WorkflowStatus.Runnable);
            ((JsonObject)parked.Data)["outcome"].Should().BeNull();

            // Publish the event the step is waiting on.
            await host.PublishEvent("kata.done", "corr-1", new JsonObject { ["severity"] = "high" });

            var done = await WaitForCompletionOrTimeout(persistence, id, TimeSpan.FromSeconds(10));
            done.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)done.Data)["outcome"]!["severity"]!.GetValue<string>().Should().Be("high");
        }
        finally { host.Stop(); }
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string workflowId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(workflowId);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated) return instance;
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("never persisted");
    }
}
