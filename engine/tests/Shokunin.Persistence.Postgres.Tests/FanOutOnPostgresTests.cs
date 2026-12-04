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
/// Task 6 of the persistence-provider rework: the second spike residual -- multi-<c>Children</c>
/// fan-out <see cref="WorkflowCore.Models.ControlPersistenceData"/> (ADR-0013) -- re-run against the
/// EF/Postgres adapter. Ports
/// <c>Shokunin.Workflows.Tests.TimerDurabilityTests.Schedule_fanout_deferred_block_survives_host_restart</c>
/// (same JSON, same assertions), which exercises exactly the shape ADR-0013 documents: a
/// <c>schedule</c> step whose loader-built <c>WorkflowStep.Children</c> holds two sibling branch
/// pointers (<see cref="Loading.Shapes.ScheduleStrategy"/>) -- the stock workflow-core fan-out
/// mechanism that, on Mongo, requires the widened <c>ObjectSerializer</c> allow-list to deserialize
/// on resume. ADR-0013 was Mongo-<c>ObjectSerializer</c>-specific; this test proves EF's JSON-blob
/// serialization path has no analog. A failure here means EF cannot persist/resume
/// <c>ControlPersistenceData</c> for multi-<c>Children</c> steps -- per the task brief, that must be
/// solved in the adapter (a serializer registration), never by forking workflow-core.
/// </summary>
public class FanOutOnPostgresTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public FanOutOnPostgresTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Shared harness -- mirrors TimerDurabilityTests.BuildHost (DI-registered loader, the full
    // engine stack) but swaps Mongo persistence for AddPostgresPersistence.
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(PostgresFixture fixture)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(fixture.ConnectionString, pollInterval: TimeSpan.FromMilliseconds(250));
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["noop"] = typeof(NoopStep),
            ["MarkScheduled"] = typeof(MarkScheduledBodyStep),
            ["MarkMainContinued"] = typeof(MarkMainContinuedBodyStep),
        }));
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<StepErrorPolicyEnforcer>();
        services.AddTransient<NoopStep>();
        services.AddTransient<MarkScheduledBodyStep>();
        services.AddTransient<MarkMainContinuedBodyStep>();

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

    // ------------------------------------------------------------------------------------------
    // Step bodies for the JSON workflow below -- kept local (not referenced from
    // Shokunin.Workflows.Tests) per the task brief's self-contained-tests instruction.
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

    public sealed class NoopStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("NoopStep", "Test step NoopStep.", "Test");

        protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult(Unit.Value);
    }

    /// <summary>The deferred (schedule) branch's body -- mirrors <c>LoaderScheduleTests.MarkScheduledBodyStep</c>.</summary>
    public sealed class MarkScheduledBodyStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkScheduledBodyStep", "Test step MarkScheduledBodyStep.", "Test");

        protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
        {
            ((JsonObject)ctx.Workflow.Data)["scheduled"] = true;
            return Task.FromResult(Unit.Value);
        }
    }

    /// <summary>The `next` (main-continuation) branch's body -- mirrors <c>LoaderScheduleTests.MarkMainContinuedBodyStep</c>.</summary>
    public sealed class MarkMainContinuedBodyStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkMainContinuedBodyStep", "Test step MarkMainContinuedBodyStep.", "Test");

        protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
        {
            ((JsonObject)ctx.Workflow.Data)["mainContinued"] = true;
            return Task.FromResult(Unit.Value);
        }
    }

    /// <summary>
    /// The multi-<c>Children</c> fan-out durability proof: the <c>schedule</c> step's loader-built
    /// <c>WorkflowStep.Children</c> holds two sibling branch pointers -- the main-continuation branch
    /// and the deferred (parked) branch. The main branch reaches completion essentially immediately
    /// while the deferred branch is still parked, the host process dies (simulated by
    /// <c>host1.Stop()</c>) while that <c>ControlPersistenceData</c> fan-out state is the only thing
    /// keeping the instance from <c>Complete</c>, and a FRESH host on the SAME Postgres database
    /// resumes and completes the deferred branch after its full interval.
    /// </summary>
    [Fact]
    public async Task Schedule_fanout_deferred_block_survives_host_restart_on_postgres()
    {
        const string json = """
        {
          "id": "loader-schedule-restart", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "s", "stepType": "noop", "schedule": "00:00:05", "next": "main",
              "do": [ { "id": "mark", "stepType": "MarkScheduled" } ] },
            { "id": "main", "stepType": "MarkMainContinued" }
          ]
        }
        """;

        var interval = TimeSpan.FromSeconds(5);
        const string definitionId = "loader-schedule-restart";

        string workflowId;
        DateTime startedAt;

        // --- host1: start the workflow, let the main branch continue (and the whole instance
        // therefore already reach Complete-except-for-the-parked-branch) while the schedule branch
        // parks, then kill the host well before the interval elapses. ---
        using (var provider1 = BuildHost(_fixture))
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
                startedAt = DateTime.UtcNow;
                workflowId = await host1.StartWorkflow(definitionId, new JsonObject());

                // The main branch must continue essentially immediately -- confirms detachment holds
                // on the Postgres-backed host too, not just in-memory/Mongo.
                var afterMain = await WaitUntil(
                    persistence1, workflowId,
                    data => data["mainContinued"]?.GetValue<bool>() == true,
                    TimeSpan.FromSeconds(10));
                var mainContinuedElapsed = DateTime.UtcNow - startedAt;
                mainContinuedElapsed.Should().BeLessThan(
                    TimeSpan.FromSeconds(2), "main branch must continue immediately, well inside the 5s interval");

                // Not scheduled yet -- parked on the schedule branch. The whole INSTANCE has not yet
                // reached Complete, because the schedule branch's pointer -- and its
                // ControlPersistenceData fan-out state -- is still parked.
                ((JsonObject)afterMain.Data)["scheduled"].Should().BeNull();
                afterMain.Status.Should().Be(WorkflowStatus.Runnable);

                // Give the Schedule step's own sleep-persistence a moment to land before simulating
                // process death, so the kill genuinely happens mid-park, not mid-startup.
                await Task.Delay(500);
            }
            finally
            {
                host1.Stop(); // simulate process death while the schedule branch is parked
            }
        }

        // --- host2: a FRESH host/DI-container against the SAME Postgres database, same definition. ---
        using var provider2 = BuildHost(_fixture);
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
            var completed = await WaitForCompletionOrTimeout(persistence2, workflowId, TimeSpan.FromSeconds(20));
            var elapsed = DateTime.UtcNow - startedAt;

            completed.Status.Should().Be(WorkflowStatus.Complete);
            var data = (JsonObject)completed.Data;
            data["mainContinued"]!.GetValue<bool>().Should().BeTrue();
            data["scheduled"]!.GetValue<bool>().Should().BeTrue();

            // The timer actually waited out its full interval across the restart -- it didn't fire
            // early just because a fresh host picked the instance back up.
            elapsed.Should().BeGreaterOrEqualTo(interval);
        }
        finally
        {
            host2.Stop();
        }
    }
}
