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
/// Task 4 of the kata-orchestration-spine -- the NON-NEGOTIABLE publish-before-subscribe race proof.
/// The kata-orchestration slice-1 design deliberately puts NO deadline on the <c>waitFor</c> step: if
/// a kata dies, the workflow parks forever and recovery is manual. That is only a safe design if a
/// hang ALWAYS means "the event never came" and NEVER "the event came but was dropped because it was
/// published before the workflow subscribed". This test forces the adversarial ordering -- publish the
/// event WHILE the instance is still parked on a preceding <c>delay</c> step, i.e. before it has ever
/// subscribed to <c>kata.done</c> -- and asserts the workflow still resumes. <see cref="EventWaitStep"/>
/// sets <c>EffectiveDate = DateTime.MinValue</c> by design (see <c>LoaderWaitForTests</c> and the
/// <c>waitFor</c> shape strategy); this test is the Mongo-backed, end-to-end proof that workflow-core
/// actually honors that and matches a STORED event to a LATER subscription, not just that the loader
/// wires the flag. If workflow-core instead drops events with no current subscriber, this test hangs
/// and times out -- per ADR-0002, that would be an architectural wall (stop and redesign the runner
/// seam), not a bug to hack around by weakening this assertion or adding a deadline.
/// </summary>
public class WaitForRaceTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public WaitForRaceTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Shared harness -- mirrors LoaderBranchingTests.BuildHost (Mongo, DI-registered loader).
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(
        MongoFixture fixture, string databaseName, IBinderRegistry registry, IStepTypeRegistry stepTypes,
        params Type[] stepBodyTypes)
    {
        ScopedWorkflowDataSerialization.EnsureRegistered();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(options =>
        {
            options.UseMongoDB(fixture.ConnectionString, databaseName);
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });
        services.AddSingleton(registry);
        services.AddSingleton(stepTypes);
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        foreach (var stepBodyType in stepBodyTypes)
        {
            services.AddTransient(stepBodyType);
        }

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

    // ------------------------------------------------------------------------------------------
    // Step bodies for the JSON workflow below.
    // ------------------------------------------------------------------------------------------

    /// <summary>The delay/waitFor steps in the JSON below use the shared "noop" stepType -- <see cref="TimerTestHarness.NoopStep"/>.</summary>

    /// <summary>Marks completion at the step's declared <c>outputPath</c> -- mirrors <c>LoaderWaitForTests.MarkDoneStep</c>.</summary>
    public sealed class MarkDoneStep : SchemaStep<JsonObject, bool>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkDoneStep", "Test step MarkDoneStep.", "Test");

        protected override Task<bool> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult(true);
    }

    private const string Json = """
    {
      "id": "waitfor-race",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "settle", "stepType": "noop", "delay": "00:00:03", "next": "wait" },
        { "id": "wait", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "race-key" }, "outputPath": "$.outcome", "next": "done" },
        { "id": "done", "stepType": "MarkDone", "outputPath": "$.done" }
      ]
    }
    """;

    [Fact]
    public async Task Event_published_before_subscription_still_resumes_the_workflow()
    {
        const string databaseName = "shokunin_waitfor_race";

        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["noop"] = typeof(NoopStep),
            ["MarkDone"] = typeof(MarkDoneStep),
        });

        using var provider = BuildHost(
            _fixture, databaseName, registry, stepTypes, typeof(NoopStep), typeof(MarkDoneStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        workflowRegistry.RegisterWorkflow(loader.Load(Json));

        host.Start();
        try
        {
            var id = await host.StartWorkflow("waitfor-race", new JsonObject());

            // Publish IMMEDIATELY -- the instance is still parked on the 3s delay, has not
            // subscribed to the event yet. This forces the adversarial "publish before subscribe"
            // ordering the whole no-deadline design depends on tolerating.
            await host.PublishEvent("kata.done", "race-key", new JsonObject { ["severity"] = "high" });

            // If workflow-core drops an event with no matching subscriber at publish time, this
            // hangs and times out -- that would be the architectural wall per ADR-0002.
            var done = await WaitForCompletionOrTimeout(persistence, id, TimeSpan.FromSeconds(20));
            done.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)done.Data)["outcome"]!["severity"]!.GetValue<string>().Should().Be("high");
        }
        finally
        {
            host.Stop();
        }
    }
}
