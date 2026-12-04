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

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// Task 6 of the persistence-provider rework: the spike residual <c>WaitForDurabilityTests</c>
/// (Mongo) did not cover -- <see cref="WorkflowCore.Models.Event.EventData"/> /
/// <see cref="WorkflowCore.Models.ExecutionPointer.EventData"/>, the <c>waitFor</c> park -&gt;
/// <c>PublishEvent</c> -&gt; resume + payload-landing path ADR-0006 amended for Mongo -- re-run here
/// against the EF/Postgres adapter. Same JSON, same assertions as
/// <c>Shokunin.Workflows.Tests.WaitForDurabilityTests.WaitFor_parks_in_mongo_and_resumes_after_host_restart_when_event_published</c>,
/// just hosted via <see cref="PostgresPersistenceRegistration.AddPostgresPersistence"/> instead of
/// <c>UseMongoDB</c>. This is the kill-switch test: a failure here would mean
/// <c>EventData</c> does not round-trip through EF/Postgres (the ADR-0006 wall reproduced in EF
/// form), which per the task brief must be solved in the adapter (a serializer registration), never
/// by forking workflow-core.
/// </summary>
public class WaitForOnPostgresTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public WaitForOnPostgresTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Shared harness -- mirrors WaitForDurabilityTests.BuildHost (DI-registered loader, the full
    // engine stack) but swaps Mongo persistence for AddPostgresPersistence. No
    // ScopedWorkflowDataSerialization.EnsureRegistered() call -- that seam is Mongo-only (CLAUDE.md).
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(
        PostgresFixture fixture, IBinderRegistry registry, IStepTypeRegistry stepTypes,
        params Type[] stepBodyTypes)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(fixture.ConnectionString, pollInterval: TimeSpan.FromMilliseconds(250));
        services.AddSingleton(registry);
        services.AddSingleton(stepTypes);
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<StepErrorPolicyEnforcer>();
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
    // kept local (not referenced from Shokunin.Workflows.Tests) per the task brief's
    // self-contained-tests instruction.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Marker output type for a side-effect-only <c>SchemaStep</c> leaf -- mirrors
    /// <c>Shokunin.Workflows.Tests</c>' own local (not library-shipped) <c>Unit</c> convention
    /// (declared in <c>SchemaStepItemModeTests.cs</c>), reproduced here since this project cannot
    /// reference that test assembly.
    /// </summary>
    public sealed record Unit
    {
        public static readonly Unit Value = new();
    }

    /// <summary>Side-effect-free filler leaf -- mirrors <c>Shokunin.Workflows.Tests.NoopStep</c>.</summary>
    public sealed class NoopStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("NoopStep", "Test step NoopStep.", "Test");

        protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult(Unit.Value);
    }

    /// <summary>Marks completion at the step's declared <c>outputPath</c> -- mirrors <c>WaitForDurabilityTests.MarkDoneStep</c>.</summary>
    public sealed class MarkDoneStep : SchemaStep<JsonObject, bool>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkDoneStep", "Test step MarkDoneStep.", "Test");

        protected override Task<bool> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult(true);
    }

    /// <summary>
    /// Proof that a workflow parked on a <c>waitFor</c> step (exercised through the JSON loader)
    /// survives a host process death (simulated by host1.Stop()), and resumes when the event is
    /// published to a FRESH host on the SAME Postgres database. The published event payload
    /// round-trips correctly through EF/Postgres persistence and lands at <c>outputPath</c>,
    /// confirming the ADR-0006 EventData wall has no analog on the EF adapter.
    /// </summary>
    [Fact]
    public async Task WaitFor_parks_in_postgres_and_resumes_after_host_restart_when_event_published()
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

        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["noop"] = typeof(NoopStep),
            ["MarkDone"] = typeof(MarkDoneStep),
        });

        string workflowId;

        // --- host1: start the workflow, let it reach and persist the parked wait, then simulate process death. ---
        using (var provider1 = BuildHost(_fixture, registry, stepTypes, typeof(NoopStep), typeof(MarkDoneStep)))
        {
            var host1 = provider1.GetRequiredService<IWorkflowHost>();
            var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
            var persistence1 = provider1.GetRequiredService<IPersistenceProvider>();
            var loader1 = provider1.GetRequiredService<ShokuninDefinitionLoader>();
            var enforcer1 = provider1.GetRequiredService<StepErrorPolicyEnforcer>();
            registry1.RegisterWorkflow(loader1.Load(json));

            host1.OnStepError += enforcer1.Handle;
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

        // --- host2: a FRESH host/DI-container against the SAME Postgres database, same definition. ---
        using var provider2 = BuildHost(_fixture, registry, stepTypes, typeof(NoopStep), typeof(MarkDoneStep));
        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        var loader2 = provider2.GetRequiredService<ShokuninDefinitionLoader>();
        var enforcer2 = provider2.GetRequiredService<StepErrorPolicyEnforcer>();
        registry2.RegisterWorkflow(loader2.Load(json));

        host2.OnStepError += enforcer2.Handle;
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
