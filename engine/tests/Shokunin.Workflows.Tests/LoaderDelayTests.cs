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
/// Tests for <see cref="ShokuninDefinitionLoader"/>'s <c>delay</c> leaf shape (Task 3 of the
/// timer-primitives port): a stock <see cref="WorkflowCore.Primitives.Delay"/>
/// <see cref="WorkflowStep{TStepBody}"/> wrapping a literal-or-binder-path interval. Proves the
/// "a timer is not a branch point"/"a delay is a leaf pause with no body" load-time rejections, the
/// actual pause-then-continue behavior end to end, and -- the non-negotiable proof this task exists
/// for -- that a THROWING interval delegate (a binder-path interval resolving to nothing) is caught
/// as <see cref="WorkflowErrorHandling.Terminate"/>, not native workflow-core's own uncapped-retry
/// default (ADR-0009's trap). Task 2's own spike proved only the literal-interval path; this is the
/// first proof of the runtime binder-path interval failure mode.
/// </summary>
public class LoaderDelayTests
{
    [Fact]
    public void Delay_with_outcomes_is_rejected_at_load()
    {
        const string json = """
        {
          "id": "wf-delay-branch", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "d", "stepType": "noop", "delay": "00:00:01",
              "outcomes": { "a": "x" }, "outcomeFrom": "$.k" },
            { "id": "x", "stepType": "noop" }
          ]
        }
        """;
        var loader = TimerTestHarness.BuildLoader();

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>().WithMessage("*not a branch*");
    }

    [Fact]
    public void Delay_with_a_do_body_is_rejected_at_load()
    {
        const string json = """
        {
          "id": "wf-delay-do", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "d", "stepType": "noop", "delay": "00:00:01",
              "do": [ { "id": "b", "stepType": "noop" } ] }
          ]
        }
        """;
        var loader = TimerTestHarness.BuildLoader();

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Delay_workflow_completes_after_the_interval()
    {
        const string json = """
        {
          "id": "wf-delay-complete", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "d", "stepType": "noop", "delay": "00:00:01", "next": "mark" },
            { "id": "mark", "stepType": "MarkStep" }
          ]
        }
        """;

        var services = new ServiceCollection();
        services.AddLogging();
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        var (provider, loader) = TimerTestHarness.BuildInMemoryHost(services, ("MarkStep", typeof(MarkAfterDelayStep)));
        var definition = loader.Load(json);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var wfId = await host.StartWorkflow("wf-delay-complete", new JsonObject());
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Should().Contain("__after-delay__");
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Delay_with_a_bad_path_interval_terminates()
    {
        const string json = """
        {
          "id": "wf-delay-bad-path", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "d", "stepType": "noop", "delay": "$.missing" }
          ]
        }
        """;

        var services = new ServiceCollection();
        services.AddLogging();
        var (provider, loader) = TimerTestHarness.BuildInMemoryHost(services);
        var definition = loader.Load(json);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            // `data` has no "missing" key -- the interval delegate's binder.Select resolves to null,
            // IntervalBinding.ToTimeSpan throws, and the container's ErrorBehavior=Terminate must
            // catch that as a Terminate, never a retry/stall.
            var wfId = await host.StartWorkflow("wf-delay-bad-path", new JsonObject());
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Terminated);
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
/// A PLAIN (whole-document-bound) post-delay marker step, test-local: records that it ran into the
/// shared <see cref="IItemSink"/> harness. Mirrors <c>LoaderIfTests.AfterIfStep</c>'s shape.
/// </summary>
public sealed class MarkAfterDelayStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkAfterDelayStep", "Test step MarkAfterDelayStep.", "Test");

    private readonly IItemSink _sink;

    public MarkAfterDelayStep(IItemSink sink) => _sink = sink;

    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
    {
        _sink.Record("__after-delay__");
        return Task.FromResult(Unit.Value);
    }
}
