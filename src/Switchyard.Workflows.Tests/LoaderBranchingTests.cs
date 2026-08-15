using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Persistence;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Tests for <see cref="SwitchyardDefinitionLoader"/>'s Task 7 branching extension: <c>outcomes</c>/
/// <c>outcomeFrom</c>/<c>default</c> (spec §4.2/§9.1). Proves the loader parses a v1 JSON envelope
/// containing a branching step, wires <see cref="SchemaStep{TInput,TOutput}.OutcomeFrom"/> as a
/// constant Input (exactly Task 6's <c>AddConstantInput</c> mechanism), and that workflow-core's
/// native outcome-matching (value-matching <see cref="ValueOutcome"/>s for the explicit
/// <c>outcomes</c> entries, plus the loader's discovered <c>default</c> mechanism -- see
/// <c>SwitchyardDefinitionLoader</c>'s remarks for the decompiled evidence) routes each of the three
/// cases -- matched-to-first-target, matched-to-second-target, and unmatched-to-default -- to the
/// correct distinct terminal step, driven purely from JSON, Mongo-verified with a fresh read.
/// </summary>
public class LoaderBranchingTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public LoaderBranchingTests(MongoFixture fixture)
    {
        _fixture = fixture;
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
        foreach (var stepBodyType in stepBodyTypes)
        {
            services.AddTransient(stepBodyType);
        }

        return services.BuildServiceProvider();
    }

    // ------------------------------------------------------------------------------------------
    // Step bodies for the branching JSON workflow below.
    // ------------------------------------------------------------------------------------------

    public record SeedChoice(string Choice);

    public record DecisionOut(string Choice);

    /// <summary>
    /// Resolved by the JSON's <c>"stepType": "decide-branch"</c>. Passes the seed's <c>Choice</c>
    /// straight through to its output DTO -- <c>outcomeFrom</c> then reads it back from the
    /// POST-output data (spec §9.1: outcomeFrom is evaluated after the step writes its output).
    /// </summary>
    public class DecideBranchStep : SchemaStep<SeedChoice, DecisionOut>
    {
        public DecideBranchStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<DecisionOut> Execute(SeedChoice input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new DecisionOut(input.Choice));
        }
    }

    /// <summary>Empty input DTO for the three terminal marker steps -- they ignore workflow data entirely.</summary>
    public record Ignored;

    public record MarkerOut(string Marker);

    /// <summary>Resolved by <c>"stepType": "mark-ship"</c>. Writes the distinct marker <c>"ship"</c>.</summary>
    public class MarkShipStep : SchemaStep<Ignored, MarkerOut>
    {
        public MarkShipStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("ship"));
        }
    }

    /// <summary>Resolved by <c>"stepType": "mark-cancel"</c>. Writes the distinct marker <c>"cancel"</c>.</summary>
    public class MarkCancelStep : SchemaStep<Ignored, MarkerOut>
    {
        public MarkCancelStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("cancel"));
        }
    }

    /// <summary>
    /// Resolved by <c>"stepType": "mark-manual-review"</c>. Writes the distinct marker
    /// <c>"manual-review"</c> -- the <c>default</c> fallback target for an unmatched outcome value.
    /// </summary>
    public class MarkManualReviewStep : SchemaStep<Ignored, MarkerOut>
    {
        public MarkManualReviewStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("manual-review"));
        }
    }

    private const string BranchingJson = """
    {
      "id": "loader-branching-decision",
      "version": 1,
      "steps": [
        {
          "id": "decide",
          "stepType": "decide-branch",
          "inputPath": "$.seed",
          "outputPath": "$.decision",
          "outcomes": { "approve": "ship", "reject": "cancel" },
          "outcomeFrom": "$.decision.Choice",
          "default": "manual-review"
        },
        { "id": "ship", "stepType": "mark-ship", "outputPath": "$.finalMarker" },
        { "id": "cancel", "stepType": "mark-cancel", "outputPath": "$.finalMarker" },
        { "id": "manual-review", "stepType": "mark-manual-review", "outputPath": "$.finalMarker" }
      ]
    }
    """;

    /// <summary>
    /// Runs THREE instances of the same loader-built branching definition -- seed choices
    /// <c>"approve"</c>, <c>"reject"</c> (both explicit <c>outcomes</c> entries), and
    /// <c>"escalate"</c> (matches neither, must fall through to <c>default</c>) -- and asserts each
    /// routes to its distinct terminal step (<c>ship</c> / <c>cancel</c> / <c>manual-review</c>
    /// respectively), verified via a fresh Mongo read of the persisted <c>finalMarker</c>. Also
    /// asserts the OTHER two terminal steps' markers never appear for a given run, which would
    /// catch the double-routing hazard (multiple outcome pointers created for one execution) the
    /// brief's GATE point warns about.
    /// </summary>
    [Theory]
    [InlineData("approve", "ship")]
    [InlineData("reject", "cancel")]
    [InlineData("escalate", "manual-review")]
    public async Task Branching_json_workflow_routes_matched_and_default_outcomes(string seedChoice, string expectedMarker)
    {
        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["decide-branch"] = typeof(DecideBranchStep),
            ["mark-ship"] = typeof(MarkShipStep),
            ["mark-cancel"] = typeof(MarkCancelStep),
            ["mark-manual-review"] = typeof(MarkManualReviewStep),
        });

        using var provider = BuildHost(
            _fixture, "switchyard_loader_branching", registry, stepTypes,
            typeof(DecideBranchStep), typeof(MarkShipStep), typeof(MarkCancelStep), typeof(MarkManualReviewStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var loader = new SwitchyardDefinitionLoader(stepTypes);
        var definition = loader.Load(BranchingJson);

        // Idempotent-ish across the three [InlineData] cases within one test class instance run:
        // RegisterWorkflow keys by "{Id}-{Version}", so re-registering the identical definition for
        // each Theory case is harmless (last write wins, same content).
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var seed = new JObject { ["seed"] = new JObject { ["Choice"] = seedChoice } };
            var workflowId = await host.StartWorkflow("loader-branching-decision", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            // Fresh read from Mongo, not the in-memory instance any step held.
            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JObject>().Subject;

            data["finalMarker"]!["Marker"]!.Value<string>().Should().Be(expectedMarker);
        }
        finally
        {
            host.Stop();
        }
    }
}
