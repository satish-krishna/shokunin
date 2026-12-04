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
/// Task 5 of the kata-orchestration-spine: the durability proof that a loader-built <c>waitFor</c> step
/// (<see cref="Loading.Shapes.WaitForStrategy"/>, exercised through
/// <see cref="ShokuninDefinitionLoader.Load"/> -- not a hand-built <see cref="WorkflowDefinition"/>)
/// actually parks in Mongo and resumes correctly across a host process restart when the event is
/// published to a fresh host on the same database. This mirrors
/// <see cref="TimerDurabilityTests.Delay_parks_in_mongo_and_resumes_after_host_restart"/> but for
/// the event-based path, proving the parked instance survives a restart and the event payload
/// round-trips through Mongo persistence.
/// </summary>
public class WaitForDurabilityTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public WaitForDurabilityTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Shared harness -- mirrors TimerDurabilityTests.BuildHost (Mongo, DI-registered loader) and
    // WaitForCompletionOrTimeout polling helper.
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
    // Step bodies for the JSON workflow below -- plain (whole-document-bound) SchemaStep leaves,
    // each writing a single boolean marker at its declared outputPath.
    // ------------------------------------------------------------------------------------------

    /// <summary>Marks completion at the step's declared <c>outputPath</c> -- mirrors <c>LoaderWaitForTests.MarkDoneStep</c>.</summary>
    public sealed class MarkDoneStep : SchemaStep<JsonObject, bool>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkDoneStep", "Test step MarkDoneStep.", "Test");

        protected override Task<bool> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult(true);
    }

    /// <summary>
    /// Task 5: proof that a workflow parked on a <c>waitFor</c> step (exercised through the JSON loader)
    /// survives a host process death (simulated by host1.Stop()), and resumes when the event is published
    /// to a FRESH host on the SAME Mongo database. The published event payload round-trips correctly
    /// through Mongo persistence and lands at <c>outputPath</c>, confirming the serialization wall holds.
    /// </summary>
    [Fact]
    public async Task WaitFor_parks_in_mongo_and_resumes_after_host_restart_when_event_published()
    {
        const string json = """
        {
          "id": "waitfor-restart",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "wait", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "restart-key" }, "outputPath": "$.outcome", "next": "done" },
            { "id": "done", "stepType": "MarkDone", "outputPath": "$.done" }
          ]
        }
        """;
        const string databaseName = "shokunin_waitfor_restart";

        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["noop"] = typeof(NoopStep),
            ["MarkDone"] = typeof(MarkDoneStep),
        });

        string workflowId;

        // --- host1: start the workflow, let it reach and persist the parked wait, then simulate process death. ---
        using (var provider1 = BuildHost(_fixture, databaseName, registry, stepTypes, typeof(NoopStep), typeof(MarkDoneStep)))
        {
            var host1 = provider1.GetRequiredService<IWorkflowHost>();
            var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
            var persistence1 = provider1.GetRequiredService<IPersistenceProvider>();
            var loader1 = provider1.GetRequiredService<ShokuninDefinitionLoader>();
            registry1.RegisterWorkflow(loader1.Load(json));

            host1.Start();
            try
            {
                workflowId = await host1.StartWorkflow("waitfor-restart", new JsonObject());

                // Let it reach and persist the parked wait, then check the state before killing the host.
                await Task.Delay(1000);

                var parked = await persistence1.GetWorkflowInstance(workflowId);
                parked.Status.Should().Be(WorkflowStatus.Runnable);
                ((JsonObject)parked.Data)["outcome"].Should().BeNull();
            }
            finally
            {
                host1.Stop(); // simulate process death while parked on the waitFor
            }
        }

        // --- host2: a FRESH host/DI-container against the SAME Mongo database, same definition. ---
        using var provider2 = BuildHost(_fixture, databaseName, registry, stepTypes, typeof(NoopStep), typeof(MarkDoneStep));
        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        var loader2 = provider2.GetRequiredService<ShokuninDefinitionLoader>();
        registry2.RegisterWorkflow(loader2.Load(json));

        host2.Start();
        try
        {
            // Publish the event with a JsonObject payload to the fresh host.
            await host2.PublishEvent("kata.done", "restart-key", new JsonObject { ["severity"] = "medium" });

            // Wait for the instance to reach Complete status with the event payload landed.
            var completed = await WaitForCompletionOrTimeout(persistence2, workflowId, TimeSpan.FromSeconds(15));

            completed.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)completed.Data)["outcome"]!["severity"]!.GetValue<string>().Should().Be("medium");
            ((JsonObject)completed.Data)["done"].Should().NotBeNull();
        }
        finally
        {
            host2.Stop();
        }
    }
}
