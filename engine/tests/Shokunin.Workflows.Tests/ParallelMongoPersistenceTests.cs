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
/// Task 8a regression: proves a loader-built <c>parallel</c> container (<see
/// cref="Loading.Shapes.ParallelStrategy"/>, exercised through <see
/// cref="ShokuninDefinitionLoader.Load"/>) actually persists on a Mongo-backed host, not just
/// in-memory. <c>LoaderParallelTests</c> proves the shape works end to end, but only against the
/// default in-memory persistence provider -- it never exercises Mongo, so it could not have caught
/// the wall <c>ScheduleFanoutProofTests</c> found: any <see cref="WorkflowStep{TStepBody}"/> with more
/// than one <c>Children</c> entry (the <see cref="WorkflowCore.Primitives.Sequence"/>-container
/// fan-out both <c>parallel</c> and the upcoming <c>schedule</c> use) persists a
/// <c>WorkflowCore.Models.ControlPersistenceData</c>, which MongoDB.Driver's default
/// <c>ObjectSerializer</c> allow-list rejects outright.
/// </summary>
/// <remarks>
/// Without the Task 8a fix (the scoped <c>ObjectSerializer</c> registration in <see
/// cref="ScopedWorkflowDataSerialization.EnsureRegistered"/>), this test fails: the two-branch
/// <c>parallel</c> fork below persists a <c>ControlPersistenceData</c> the moment it fans out, the
/// driver's default <c>ObjectSerializer</c> predicate rejects that type, and the write throws
/// (surfaced by workflow-core as a swallowed/retried persistence failure -- the pointer never
/// advances, so the workflow never reaches <see cref="WorkflowStatus.Complete"/> and
/// <c>WaitForCompletionOrTimeout</c> below times out). This is exactly the failure Task 7's
/// <c>ScheduleFanoutProofTests</c> found and worked around locally; this test proves the fix now
/// lives in production code and covers the already-merged <c>parallel</c> shape, not just the spike.
/// </remarks>
public class ParallelMongoPersistenceTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public ParallelMongoPersistenceTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Shared harness -- mirrors TimerDurabilityTests.BuildHost (Mongo, DI-registered loader).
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
            ["MarkBranchA"] = typeof(MarkBranchAStep),
            ["MarkBranchB"] = typeof(MarkBranchBStep),
            ["MarkJoined"] = typeof(MarkJoinedStep),
        }));
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddTransient<MarkBranchAStep>();
        services.AddTransient<MarkBranchBStep>();
        services.AddTransient<MarkJoinedStep>();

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
    // Step bodies -- plain (whole-document-bound), side-effect-only SchemaStep leaves, each writing
    // its own boolean marker directly onto Data (mirrors TimerDurabilityTests.IncrementCountStep's
    // direct-mutation style; a parallel branch step is Discarded-output, so a write-back DTO would
    // never reach Data -- see ParallelStrategy / LoaderParallelTests' MarkStep remarks).
    // ------------------------------------------------------------------------------------------

    public sealed class MarkBranchAStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkBranchAStep", "Test step MarkBranchAStep.", "Test");

        protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
        {
            ((JsonObject)ctx.Workflow.Data)["branchA"] = true;
            return Task.FromResult(Unit.Value);
        }
    }

    public sealed class MarkBranchBStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkBranchBStep", "Test step MarkBranchBStep.", "Test");

        protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
        {
            ((JsonObject)ctx.Workflow.Data)["branchB"] = true;
            return Task.FromResult(Unit.Value);
        }
    }

    public sealed class MarkJoinedStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkJoinedStep", "Test step MarkJoinedStep.", "Test");

        protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
        {
            ((JsonObject)ctx.Workflow.Data)["joined"] = true;
            return Task.FromResult(Unit.Value);
        }
    }

    /// <summary>
    /// Two-branch <c>parallel</c> container (the >1-<c>Children</c> <see
    /// cref="WorkflowCore.Primitives.Sequence"/> fan-out shape the Task 8a fix targets), loaded via
    /// the real JSON loader and run to completion on a Mongo-backed host. Asserts both branches'
    /// observable side effects (Data writes) round-trip through Mongo persistence and the container
    /// joins and continues to <c>next</c> -- proving the >1-child fan-out survives the
    /// <c>ControlPersistenceData</c> write that a bare-default <c>ObjectSerializer</c> would reject.
    /// </summary>
    [Fact]
    public async Task Parallel_container_completes_and_persists_both_branch_side_effects_on_mongo()
    {
        const string json = """
        {
          "id": "mongo-parallel-fanout",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "par", "stepType": "parallel", "branches": [
                [ { "id": "b1", "stepType": "MarkBranchA" } ],
                [ { "id": "b2", "stepType": "MarkBranchB" } ]
              ], "next": "joined" },
            { "id": "joined", "stepType": "MarkJoined" }
          ]
        }
        """;

        const string definitionId = "mongo-parallel-fanout";
        const string databaseName = "shokunin_parallel_mongo_persistence";

        using var provider = BuildHost(_fixture, databaseName);
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        registry.RegisterWorkflow(loader.Load(json));

        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow(definitionId, new JsonObject());
            var completed = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(20));

            completed.Status.Should().Be(WorkflowStatus.Complete);

            // A fresh read straight from Mongo (not the in-memory instance the host still holds) --
            // proves the branch writes actually round-tripped through the ObjectSerializer-guarded
            // Mongo write path, not merely survived in process memory.
            var fresh = await persistence.GetWorkflowInstance(workflowId);
            var data = (JsonObject)fresh.Data;
            data["branchA"]!.GetValue<bool>().Should().BeTrue("branch A's write must have persisted through Mongo");
            data["branchB"]!.GetValue<bool>().Should().BeTrue("branch B's write must have persisted through Mongo");
            data["joined"]!.GetValue<bool>().Should().BeTrue("the container must join both branches and continue to next");
        }
        finally
        {
            host.Stop();
        }
    }
}
