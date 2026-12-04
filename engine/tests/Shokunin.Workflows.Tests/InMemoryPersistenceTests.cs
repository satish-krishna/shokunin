using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Proves <c>JsonObject</c>-as-<see cref="WorkflowInstance.Data"/> survives a full workflow run on
/// workflow-core's DEFAULT in-memory persistence provider (<c>services.AddWorkflow()</c> with no
/// <c>.UseMongoDB(...)</c>) -- the engine's other, sync-deployment persistence mode. Every other
/// persistence test in this project (<see cref="LoaderLeafTests"/>, <see cref="SchemaStepTests"/>,
/// etc.) runs against Mongo, so the in-memory path -- one of the two modes this engine ships -- was
/// previously completely untested, and its JsonObject story is different: the scoped Bson serializer
/// (<c>Shokunin.Persistence.Mongo.ScopedWorkflowDataSerialization</c>, <c>Shokunin.Persistence.Mongo.JsonObjectBsonSerializer</c>)
/// is MongoDB.Bson-specific and must NOT be invoked for a non-Mongo host, since its WALL guards would
/// throw with no Mongo class map registered. This test deliberately never calls
/// <c>ScopedWorkflowDataSerialization.EnsureRegistered()</c> -- it is Mongo-only machinery that has no
/// role here.
/// </summary>
public class InMemoryPersistenceTests
{
    public record SeedIn(int Value);

    public record SumOut(int Sum);

    /// <summary>Resolved by the JSON's <c>"stepType": "compute-sum"</c>.</summary>
    public class ComputeSumStep : SchemaStep<SeedIn, SumOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("ComputeSumStep", "Test step ComputeSumStep.", "Test");

        protected override Task<SumOut> Execute(SeedIn input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new SumOut(input.Value * 2));
        }
    }

    public record SumIn(int Sum);

    public record DoubledOut(bool Ok, int Sum);

    /// <summary>Resolved by the JSON's <c>"stepType": "double-sum"</c>.</summary>
    public class DoubleSumStep : SchemaStep<SumIn, DoubledOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("DoubleSumStep", "Test step DoubleSumStep.", "Test");

        protected override Task<DoubledOut> Execute(SumIn input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new DoubledOut(true, input.Sum));
        }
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

    /// <summary>
    /// Builds a host on workflow-core's DEFAULT in-memory persistence provider -- no
    /// <c>.UseMongoDB(...)</c>, no <see cref="MongoFixture"/>, and (deliberately) no
    /// <c>ScopedWorkflowDataSerialization.EnsureRegistered()</c> -- with the same full loader-path DI
    /// registrations <see cref="LoaderLeafTests"/> uses against Mongo, so this exercises the same
    /// loader-built <see cref="WorkflowDefinition"/> shape on the other persistence mode.
    /// </summary>
    private static ServiceProvider BuildHost(
        IBinderRegistry registry, IStepTypeRegistry stepTypes, params Type[] stepBodyTypes)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(); // no .UseMongoDB(...) -> workflow-core's default in-memory persistence provider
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

    [Fact]
    public async Task JsonObject_workflow_data_survives_a_full_run_on_the_in_memory_provider()
    {
        const string json = """
        {
          "id": "in-memory-linear",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "step-a", "stepType": "compute-sum", "inputPath": "$.seed", "outputPath": "$.a", "next": "step-b" },
            { "id": "step-b", "stepType": "double-sum", "inputPath": "$.a", "outputPath": "$.b" }
          ]
        }
        """;

        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["compute-sum"] = typeof(ComputeSumStep),
            ["double-sum"] = typeof(DoubleSumStep),
        });

        using var provider = BuildHost(registry, stepTypes, typeof(ComputeSumStep), typeof(DoubleSumStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var definition = loader.Load(json);

        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var seed = new JsonObject { ["seed"] = new JsonObject { ["Value"] = 21 } };
            var workflowId = await host.StartWorkflow("in-memory-linear", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;

            // Both steps' typed outputs present and intact in Data -- proves step-b genuinely
            // received step-a's output across the in-memory persistence boundary (this provider gives
            // no serialization round-trip to check, so the cross-step data flow is the proof).
            data["a"]!["Sum"]!.GetValue<int>().Should().Be(42);
            data["b"]!["Sum"]!.GetValue<int>().Should().Be(42);
            data["b"]!["Ok"]!.GetValue<bool>().Should().BeTrue();
        }
        finally
        {
            host.Stop();
        }
    }
}
