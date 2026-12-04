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
/// Tests for <see cref="ShokuninDefinitionLoader"/>'s branching support: <c>outcomes</c>/
/// <c>outcomeFrom</c>/<c>default</c>. Proves the loader parses a v1 JSON envelope
/// containing a branching step, wires <see cref="SchemaStep{TInput,TOutput}.OutcomeFrom"/> as a
/// constant Input (exactly the <c>AddConstantInput</c> mechanism), and that workflow-core's
/// native outcome-matching (value-matching <see cref="ValueOutcome"/>s for the explicit
/// <c>outcomes</c> entries, plus the loader's discovered <c>default</c> mechanism -- see
/// <c>ShokuninDefinitionLoader</c>'s remarks for the decompiled evidence) routes each of the three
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
        // Register IStepSchemaProvider in the test hosts' ServiceCollection.
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        // Register IStepErrorPolicyStore and the loader itself as DI
        // singletons so the loader is RESOLVED (not `new`-ed with a separately-constructed store).
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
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
    /// POST-output data (outcomeFrom is evaluated after the step writes its output).
    /// </summary>
    public class DecideBranchStep : SchemaStep<SeedChoice, DecisionOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("DecideBranchStep", "Test step DecideBranchStep.", "Test");

        protected override Task<DecisionOut> Execute(SeedChoice input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new DecisionOut(input.Choice));
        }
    }

    /// <summary>Empty input DTO for the three terminal marker steps -- they ignore workflow data entirely.</summary>
    public record Ignored;

    public record MarkerOut(string Marker);

    /// <summary>Resolved by <c>"stepType": "mark-ship"</c>. Writes the distinct marker <c>"ship"</c>.</summary>
    public class MarkShipStep : SchemaStep<Ignored, MarkerOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkShipStep", "Test step MarkShipStep.", "Test");

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("ship"));
        }
    }

    /// <summary>Resolved by <c>"stepType": "mark-cancel"</c>. Writes the distinct marker <c>"cancel"</c>.</summary>
    public class MarkCancelStep : SchemaStep<Ignored, MarkerOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkCancelStep", "Test step MarkCancelStep.", "Test");

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("cancel"));
        }
    }

    /// <summary>
    /// Resolved by <c>"stepType": "mark-manual-review"</c>. Writes the distinct marker
    /// <c>"manual-review"</c> -- the <c>default</c> fallback target for an unmatched outcome value.
    /// </summary>
    public class MarkManualReviewStep : SchemaStep<Ignored, MarkerOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkManualReviewStep", "Test step MarkManualReviewStep.", "Test");

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("manual-review"));
        }
    }

    private const string BranchingJson = """
    {
      "id": "loader-branching-decision",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        {
          "id": "decide",
          "stepType": "decide-branch",
          "inputPath": "$.seed",
          "outputPath": "$.decision",
          "outcomes": { "approve": "ship", "reject": "cancel" },
          "outcomeFrom": "$.decision.choice",
          "default": "manual-review"
        },
        { "id": "ship", "stepType": "mark-ship", "outputPath": "$.shipped" },
        { "id": "cancel", "stepType": "mark-cancel", "outputPath": "$.cancelled" },
        { "id": "manual-review", "stepType": "mark-manual-review", "outputPath": "$.escalated" }
      ]
    }
    """;

    /// <summary>
    /// All three leaf steps' distinct JSONPath write locations (each writes ONLY its own
    /// path, deliberately NOT a shared location), keyed the same way as <see cref="ExpectedMarker"/>
    /// so a test case can assert both "this one is present" and "the other two are absent" from the
    /// same list.
    /// </summary>
    private static readonly string[] AllMarkerPaths = { "shipped", "cancelled", "escalated" };

    /// <summary>
    /// Runs THREE instances of the same loader-built branching definition -- seed choices
    /// <c>"approve"</c>, <c>"reject"</c> (both explicit <c>outcomes</c> entries), and
    /// <c>"escalate"</c> (matches neither, must fall through to <c>default</c>) -- and asserts each
    /// routes to its distinct terminal step (<c>ship</c> / <c>cancel</c> / <c>manual-review</c>
    /// respectively), verified via a fresh Mongo read.
    /// <para>
    /// Each leaf step writes its marker to its OWN JSONPath (<c>$.shipped</c>/<c>$.cancelled</c>/
    /// <c>$.escalated</c>) rather than a shared location, and the assertions check both that the
    /// taken branch's path is present AND that the other two paths are ABSENT. This makes a
    /// double-routing regression (a matched value also hitting <c>default</c>, or vice versa) a
    /// deterministic RED: two leaf steps running in the same instance would leave two distinct paths
    /// populated instead of one, which a single shared-path assertion could miss (whichever step's
    /// write landed last would silently determine the "expected" value) but a per-path
    /// presence/absence assertion cannot.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData("approve", "shipped")]
    [InlineData("reject", "cancelled")]
    [InlineData("escalate", "escalated")]
    public async Task Branching_json_workflow_routes_matched_and_default_outcomes(string seedChoice, string expectedMarkerPath)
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
            _fixture, "shokunin_loader_branching", registry, stepTypes,
            typeof(DecideBranchStep), typeof(MarkShipStep), typeof(MarkCancelStep), typeof(MarkManualReviewStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        // Resolve the loader from the SAME DI container the host was
        // built from, rather than constructing it by hand with a separately-constructed store.
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var definition = loader.Load(BranchingJson);

        // Idempotent-ish across the three [InlineData] cases within one test class instance run:
        // RegisterWorkflow keys by "{Id}-{Version}", so re-registering the identical definition for
        // each Theory case is harmless (last write wins, same content).
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var seed = new JsonObject { ["seed"] = new JsonObject { ["choice"] = seedChoice } };
            var workflowId = await host.StartWorkflow("loader-branching-decision", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            // Fresh read from Mongo, not the in-memory instance any step held.
            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;

            // The taken branch's own path is present with its expected marker value...
            data[expectedMarkerPath].Should().NotBeNull(
                $"the '{seedChoice}' branch should have routed to the step writing '$.{expectedMarkerPath}'");
            data[expectedMarkerPath]!["marker"]!.GetValue<string>().Should().Be(expectedMarkerPath switch
            {
                "shipped" => "ship",
                "cancelled" => "cancel",
                "escalated" => "manual-review",
                _ => throw new InvalidOperationException($"Unexpected marker path '{expectedMarkerPath}'."),
            });

            // ...and NEITHER of the other two leaf steps' paths exist. If a future regression made
            // the matched ValueOutcome and the default ExpressionOutcome (or two ValueOutcomes) both
            // match the same emitted OutcomeValue, two leaf steps would run in this one instance and
            // a second path would appear here -- turning this into a deterministic failure rather
            // than a coin-flip on write order into a shared location.
            foreach (var otherPath in AllMarkerPaths)
            {
                if (otherPath == expectedMarkerPath)
                {
                    continue;
                }

                data[otherPath].Should().BeNull(
                    $"only the '{expectedMarkerPath}' branch should have run, not '{otherPath}' too " +
                    "(double-routing regression guard)");
            }
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // jmespath inputLanguage: outcomeFrom as a BARE dotted JMESPath location (no "$." prefix) --
    // the loader's enum-exhaustiveness resolution used to parse outcomeFrom through a
    // JSONPath-ONLY grammar regardless of inputLanguage and THROW (MissingDollarPrefix) on a bare
    // JMESPath path, even though it is valid JMESPath the runtime binder evaluates fine. Reuses
    // the same step bodies as the jsonpath BranchingJson case above -- inputPath/outcomeFrom are
    // bare (jmespath has no "$." root convention); outputPath stays JSONPath-prefixed (always
    // JSONPath regardless of inputLanguage, per ShokuninDefinition.InputLanguage's remarks).
    // ------------------------------------------------------------------------------------------

    private const string JmesPathBranchingJson = """
    {
      "id": "loader-branching-decision-jmespath",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "inputLanguage": "jmespath",
      "steps": [
        {
          "id": "decide",
          "stepType": "decide-branch",
          "inputPath": "seed",
          "outputPath": "$.decision",
          "outcomes": { "approve": "ship", "reject": "cancel" },
          "outcomeFrom": "decision.choice",
          "default": "manual-review"
        },
        { "id": "ship", "stepType": "mark-ship", "outputPath": "$.shipped" },
        { "id": "cancel", "stepType": "mark-cancel", "outputPath": "$.cancelled" },
        { "id": "manual-review", "stepType": "mark-manual-review", "outputPath": "$.escalated" }
      ]
    }
    """;

    /// <summary>
    /// Proves the fix end to end for a <c>jmespath</c> workflow: <c>Load()</c> does NOT throw on
    /// the bare <c>outcomeFrom</c> ("decision.choice", no leading "$."), and the loaded definition
    /// routes each of the three cases (matched-to-first-target, matched-to-second-target,
    /// unmatched-to-default) to its correct distinct terminal step -- exactly mirroring
    /// <see cref="Branching_json_workflow_routes_matched_and_default_outcomes"/>'s jsonpath
    /// assertions, so this is a same-strength behavioral proof, not a weaker "it loads" smoke test.
    /// RED before the fix (Load() throws InvalidOperationException / MissingDollarPrefix); GREEN
    /// after.
    /// </summary>
    [Theory]
    [InlineData("approve", "shipped")]
    [InlineData("reject", "cancelled")]
    [InlineData("escalate", "escalated")]
    public async Task Jmespath_bare_outcomeFrom_branching_workflow_loads_and_routes_matched_and_default_outcomes(
        string seedChoice, string expectedMarkerPath)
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
            _fixture, "shokunin_loader_branching_jmespath", registry, stepTypes,
            typeof(DecideBranchStep), typeof(MarkShipStep), typeof(MarkCancelStep), typeof(MarkManualReviewStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();

        // The critical load-time assertion: a bare JMESPath outcomeFrom must NOT throw at Load().
        var definition = loader.Load(JmesPathBranchingJson);

        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var seed = new JsonObject { ["seed"] = new JsonObject { ["choice"] = seedChoice } };
            var workflowId = await host.StartWorkflow("loader-branching-decision-jmespath", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;

            data[expectedMarkerPath].Should().NotBeNull(
                $"the '{seedChoice}' branch should have routed to the step writing '$.{expectedMarkerPath}'");
            data[expectedMarkerPath]!["marker"]!.GetValue<string>().Should().Be(expectedMarkerPath switch
            {
                "shipped" => "ship",
                "cancelled" => "cancel",
                "escalated" => "manual-review",
                _ => throw new InvalidOperationException($"Unexpected marker path '{expectedMarkerPath}'."),
            });

            foreach (var otherPath in AllMarkerPaths)
            {
                if (otherPath == expectedMarkerPath)
                {
                    continue;
                }

                data[otherPath].Should().BeNull(
                    $"only the '{expectedMarkerPath}' branch should have run, not '{otherPath}' too " +
                    "(double-routing regression guard)");
            }
        }
        finally
        {
            host.Stop();
        }
    }
}
