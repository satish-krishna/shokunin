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
/// Tests for <see cref="SchemaStep{TInput,TOutput}.RunAsync"/>'s outcome-VALUE normalization: a
/// non-string <c>outcomeFrom</c> result (JSON bool/number) is stringified to its JSON-consistent
/// text form (e.g. <c>true</c>/<c>false</c>, not C#'s <c>True</c>/<c>False</c>; <c>3</c>, not
/// <c>3.0</c>) before becoming the <see cref="ExecutionResult.Outcome(object)"/> the loader's
/// string-keyed <c>outcomes</c> map matches against. Purely additive: before this change, nothing
/// could route on a non-string outcome value at all (a boxed bool/number never
/// <c>object.Equals</c>s a JSON string key -- see
/// <see cref="Loading.SchemaStepBuilder.BuildBranchOutcomes"/>'s decompiled-evidence remarks), so it
/// always fell to <c>default</c>/the runtime unmatched-outcome guard. This class proves the new
/// routing works (string/number/bool cases) and that existing string-keyed routing is unchanged
/// (mirrors <see cref="LoaderBranchingTests"/>'s load+drive+present/absent pattern).
/// </summary>
public class OutcomeValueNormalizationTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public OutcomeValueNormalizationTests(MongoFixture fixture)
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
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        foreach (var stepBodyType in stepBodyTypes)
        {
            services.AddTransient(stepBodyType);
        }

        return services.BuildServiceProvider();
    }

    // ------------------------------------------------------------------------------------------
    // Step bodies shared by every workflow below.
    // ------------------------------------------------------------------------------------------

    /// <summary>Empty DTO -- the "decide" step never itself produces the routed value; each test's
    /// <c>outcomeFrom</c> reads straight from the seeded data instead (this step is a pure
    /// pass-through: whole-document input, empty output, so its <c>WriteOutput</c> merge is a
    /// no-op and never disturbs the seed).</summary>
    public record Ignored;

    public record MarkerOut(string Marker);

    /// <summary>Resolved by <c>"stepType": "pass-through"</c>. Every test workflow's branch point --
    /// does nothing to the data, so <c>outcomeFrom</c> always evaluates against the untouched seed.</summary>
    public class PassThroughStep : SchemaStep<Ignored, Ignored>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("PassThroughStep", "Test step PassThroughStep.", "Test");

        protected override Task<Ignored> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new Ignored());
        }
    }

    /// <summary>Resolved by <c>"stepType": "mark-a"</c>. Writes the distinct marker <c>"a"</c>.</summary>
    public class MarkAStep : SchemaStep<Ignored, MarkerOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkAStep", "Test step MarkAStep.", "Test");

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("a"));
        }
    }

    /// <summary>Resolved by <c>"stepType": "mark-b"</c>. Writes the distinct marker <c>"b"</c>.</summary>
    public class MarkBStep : SchemaStep<Ignored, MarkerOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkBStep", "Test step MarkBStep.", "Test");

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("b"));
        }
    }

    private static StepTypeRegistry StandardStepTypes() => new(new Dictionary<string, Type>
    {
        ["pass-through"] = typeof(PassThroughStep),
        ["mark-a"] = typeof(MarkAStep),
        ["mark-b"] = typeof(MarkBStep),
    });

    // ------------------------------------------------------------------------------------------
    // 1) Gnarly string-resolving routing: a jmespath outcomeFrom combining a filter, a projection,
    //    a pipe, and an index -- proving the normalization path leaves ordinary STRING routing
    //    (the untouched branch of NormalizeOutcomeValue) working end to end, not just simple cases.
    // ------------------------------------------------------------------------------------------

    private const string StringRoutingJson = """
    {
      "id": "outcome-normalize-string-jmespath",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "inputLanguage": "jmespath",
      "steps": [
        {
          "id": "decide",
          "stepType": "pass-through",
          "outcomes": { "ready": "onReady", "pending": "onPending" },
          "outcomeFrom": "body.results[?kind=='primary'].status | [0]"
        },
        { "id": "onReady", "stepType": "mark-a", "outputPath": "$.readyMarker" },
        { "id": "onPending", "stepType": "mark-b", "outputPath": "$.pendingMarker" }
      ]
    }
    """;

    [Theory]
    [InlineData("ready", "readyMarker")]
    [InlineData("pending", "pendingMarker")]
    public async Task Jmespath_filter_projection_pipe_index_outcomeFrom_routes_on_the_resolved_string(
        string primaryStatus, string expectedMarkerPath)
    {
        using var provider = BuildHost(
            _fixture, "shokunin_outcome_norm_string", new BinderRegistry(), StandardStepTypes(),
            typeof(PassThroughStep), typeof(MarkAStep), typeof(MarkBStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();

        var definition = loader.Load(StringRoutingJson);
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var seed = new JsonObject
            {
                ["body"] = new JsonObject
                {
                    ["results"] = new JsonArray
                    {
                        new JsonObject { ["kind"] = "secondary", ["status"] = "noise" },
                        new JsonObject { ["kind"] = "primary", ["status"] = primaryStatus },
                    },
                },
            };
            var workflowId = await host.StartWorkflow("outcome-normalize-string-jmespath", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;

            data[expectedMarkerPath].Should().NotBeNull(
                $"the primary status '{primaryStatus}' should have routed to the step writing '$.{expectedMarkerPath}'");

            var otherPath = expectedMarkerPath == "readyMarker" ? "pendingMarker" : "readyMarker";
            data[otherPath].Should().BeNull(
                $"only the '{expectedMarkerPath}' branch should have run, not '{otherPath}' too");
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // 2) Numeric normalization: outcomeFrom resolves to a JMESPath integer (length(...)), routed
    //    via string outcomes keys "2"/"3". Before the SchemaStep.RunAsync stringify fix, a raw
    //    boxed long/int OutcomeValue never object.Equals a string key, so this test is RED (no
    //    'default' means the step falls to the runtime unmatched-outcome guard and the instance
    //    ends Terminated, not Complete with the "3" branch's marker) before the fix and GREEN after.
    // ------------------------------------------------------------------------------------------

    private const string NumericRoutingJson = """
    {
      "id": "outcome-normalize-numeric-jmespath",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "inputLanguage": "jmespath",
      "steps": [
        {
          "id": "decide",
          "stepType": "pass-through",
          "outcomes": { "2": "onTwo", "3": "onThree" },
          "outcomeFrom": "length(body.items)"
        },
        { "id": "onTwo", "stepType": "mark-a", "outputPath": "$.twoMarker" },
        { "id": "onThree", "stepType": "mark-b", "outputPath": "$.threeMarker" }
      ]
    }
    """;

    [Fact]
    public async Task Jmespath_length_outcomeFrom_normalizes_the_integer_to_its_string_outcomes_key()
    {
        using var provider = BuildHost(
            _fixture, "shokunin_outcome_norm_numeric", new BinderRegistry(), StandardStepTypes(),
            typeof(PassThroughStep), typeof(MarkAStep), typeof(MarkBStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();

        var definition = loader.Load(NumericRoutingJson);
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var seed = new JsonObject
            {
                ["body"] = new JsonObject
                {
                    ["items"] = new JsonArray { 1, 2, 3 },
                },
            };
            var workflowId = await host.StartWorkflow("outcome-normalize-numeric-jmespath", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));

            // The critical assertion, framed to be unambiguously RED before the fix: a raw integer
            // OutcomeValue matches no string outcomes key, so pre-fix this instance falls to the
            // runtime unmatched-outcome guard and ends Terminated rather than Complete.
            instance.Status.Should().Be(WorkflowStatus.Complete,
                "length(body.items) == 3 should normalize to the string \"3\" and match the " +
                "\"3\" outcomes key -- a raw (un-normalized) integer 3 matches no string key and " +
                "would instead trip the runtime unmatched-outcome guard, terminating the instance");

            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;

            data["threeMarker"].Should().NotBeNull("3 items should route to the \"3\" outcomes key");
            data["twoMarker"].Should().BeNull("the \"2\" branch must not also have run");
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // 3) Bool normalization (the landmine): outcomeFrom resolves to a JMESPath bool (contains(...)),
    //    routed via string outcomes keys "true"/"false". This is the guard against a naive
    //    JsonValue.ToString() (which yields the CLR-cased "True"/"False", never matching a JSON-cased
    //    outcomes key) -- System.Text.Json.Nodes.JsonNode.ToString(Formatting.None) is what actually
    //    yields the JSON form, confirmed empirically (dotnet-script probe against
    //    Newtonsoft.Json 13.0.3 + JmesPath.Net 1.0.304: JsonValue(true).ToString() == "True",
    //    JsonValue(true).ToString(Formatting.None) == "true"; DevLab.JmesPath's contains(...) itself
    //    returns a JsonNodeType.Boolean token whose ToString(Formatting.None) is "true"/"false").
    // ------------------------------------------------------------------------------------------

    private const string BoolRoutingJson = """
    {
      "id": "outcome-normalize-bool-jmespath",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "inputLanguage": "jmespath",
      "steps": [
        {
          "id": "decide",
          "stepType": "pass-through",
          "outcomes": { "true": "onTrue", "false": "onFalse" },
          "outcomeFrom": "contains(body.tags, 'urgent')"
        },
        { "id": "onTrue", "stepType": "mark-a", "outputPath": "$.trueMarker" },
        { "id": "onFalse", "stepType": "mark-b", "outputPath": "$.falseMarker" }
      ]
    }
    """;

    [Fact]
    public async Task Jmespath_contains_outcomeFrom_normalizes_the_bool_to_JSON_cased_true_not_CLR_cased_True()
    {
        using var provider = BuildHost(
            _fixture, "shokunin_outcome_norm_bool", new BinderRegistry(), StandardStepTypes(),
            typeof(PassThroughStep), typeof(MarkAStep), typeof(MarkBStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();

        var definition = loader.Load(BoolRoutingJson);
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var seed = new JsonObject
            {
                ["body"] = new JsonObject
                {
                    ["tags"] = new JsonArray { "urgent", "misc" },
                },
            };
            var workflowId = await host.StartWorkflow("outcome-normalize-bool-jmespath", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete,
                "contains(body.tags, 'urgent') == true should normalize to the JSON-cased string " +
                "\"true\" and match the \"true\" outcomes key -- a CLR-cased \"True\" (naive " +
                "ToString()) would match no key and trip the runtime unmatched-outcome guard instead");

            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;

            data["trueMarker"].Should().NotBeNull("a tag list containing 'urgent' should route to the \"true\" outcomes key");
            data["falseMarker"].Should().BeNull("the \"false\" branch must not also have run");
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // 4) Regression -- existing string-enum routing is unchanged by the stringify change (the
    //    NormalizeOutcomeValue string branch is a pass-through, identical to the prior
    //    value.ToObject<object>() behavior for a JSON string). Covered in full strength by
    //    LoaderBranchingTests.Branching_json_workflow_routes_matched_and_default_outcomes
    //    (jsonpath, default inputLanguage) -- cited here rather than duplicated, and re-run as
    //    part of the same full-solution suite this change is verified against.
    // ------------------------------------------------------------------------------------------

    // ------------------------------------------------------------------------------------------
    // 5) The existing runtime unmatched-outcome fail-fast safety net
    //    (ValidationTests.Unmatched_outcome_with_no_default_ends_the_instance_terminated_not_stalled
    //    and its jmespath counterpart) is unaffected by this change -- it operates on whatever
    //    OutcomeValue SchemaStep.RunAsync emits post-normalization, and a genuinely unmatched value
    //    (a JSON string matching no outcomes key) normalizes identically to before. Re-run as part
    //    of the same full-solution suite.
    // ------------------------------------------------------------------------------------------
}
