using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.Schemas;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Tests for <see cref="StepSchemaProvider"/> (Task 9a): the step-owned JSON-schema mechanism derived
/// from a concrete <see cref="SchemaStep{TInput, TOutput}"/> subtype's DTOs (spec §4.3). Task 9b
/// (separate, not covered here) builds the inputPath/outputPath and branch-exhaustiveness validations
/// that CONSUME these schemas -- this class only proves the schema mechanism itself, including THE
/// CONSISTENCY RULE: a generated enum's schema values must match what <c>OutcomeFrom</c> actually emits
/// at runtime, resolved the same way <c>SchemaStep.RunAsync</c> resolves it -- relative to
/// <c>OutputPath</c>, against the FULL post-output document, not against the bare <c>TOutput</c> schema
/// (see <see cref="Decision_enum_schema_values_match_the_actual_runtime_emitted_JSON_at_the_nested_OutputPath_location"/>).
/// </summary>
public class StepSchemaTests
{
    // ------------------------------------------------------------------------------------------
    // Test DTOs: TOutput has a routing enum ("Decision") marked string-serialized -- the v1
    // contract StepSchema's remarks document (see task-9a-brief.md's consistency rule). The step
    // uses the CANONICAL nested pattern: OutputPath = "$.score", OutcomeFrom = "$.score.Decision".
    // ------------------------------------------------------------------------------------------

    public record ApprovalInput(string OrderId, int Amount);

    [JsonConverter(typeof(StringEnumConverter))]
    public enum ApprovalDecision
    {
        Approve,
        Reject,
        Escalate,
    }

    public record ApprovalOutput(ApprovalDecision Decision, string? Reason);

    public class ApprovalStep : SchemaStep<ApprovalInput, ApprovalOutput>
    {
        public ApprovalStep(IBinderRegistry registry) : base(registry)
        {
            OutputPath = "$.score";
            OutcomeFrom = "$.score.Decision";
        }

        protected override Task<ApprovalOutput> Execute(ApprovalInput input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new ApprovalOutput(ApprovalDecision.Approve, "looks fine"));
        }
    }

    // A second TOutput whose routing enum is NOT attributed -- Newtonsoft's default serializer emits
    // it numerically. Used to prove IsRoutingEnumStringSerialized/EnumValuesForOutcome correctly
    // distinguish this case rather than lying about it (Important finding I1 from the review).
    public enum UnattributedDecision
    {
        Approve,
        Reject,
    }

    public record NumericOutput(UnattributedDecision Decision, string? Reason);

    public class NumericDecisionStep : SchemaStep<ApprovalInput, NumericOutput>
    {
        public NumericDecisionStep(IBinderRegistry registry) : base(registry)
        {
            OutputPath = "$.score";
            OutcomeFrom = "$.score.Decision";
        }

        protected override Task<NumericOutput> Execute(ApprovalInput input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new NumericOutput(UnattributedDecision.Approve, "looks fine"));
        }
    }

    // A root-merge step (no OutputPath) -- OutcomeFrom resolves directly against TOutput's root.
    public class RootMergeStep : SchemaStep<ApprovalInput, ApprovalOutput>
    {
        public RootMergeStep(IBinderRegistry registry) : base(registry)
        {
            OutcomeFrom = "$.Decision";
        }

        protected override Task<ApprovalOutput> Execute(ApprovalInput input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new ApprovalOutput(ApprovalDecision.Approve, "looks fine"));
        }
    }

    // A Type that is NOT a SchemaStep<,> subtype at all.
    private sealed class NotAStep
    {
    }

    // ------------------------------------------------------------------------------------------
    // Input/output shape.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void GetSchema_reflects_TInput_and_TOutput_shape_from_the_concrete_step_type()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        schema.Input.ActualProperties.Keys.Should().BeEquivalentTo("OrderId", "Amount");
        schema.Input.ActualProperties["OrderId"].ActualTypeSchema.Type.Should().Be(NJsonSchema.JsonObjectType.String);
        schema.Input.ActualProperties["Amount"].ActualTypeSchema.Type.Should().Be(NJsonSchema.JsonObjectType.Integer);

        schema.Output.ActualProperties.Keys.Should().BeEquivalentTo("Decision", "Reason");
    }

    // ------------------------------------------------------------------------------------------
    // EnumValuesAt: resolves DIRECTLY against Output's root (no OutputPath awareness).
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void EnumValuesAt_resolves_the_routing_enum_property_directly_against_Output_root()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        // NOT the step's actual OutcomeFrom ("$.score.Decision") -- EnumValuesAt has no OutputPath
        // awareness, so it resolves directly against the bare TOutput schema where Decision is root.
        var values = schema.EnumValuesAt("$.Decision");

        values.Should().NotBeNull();
        values!.Should().BeEquivalentTo("Approve", "Reject", "Escalate");
    }

    [Fact]
    public void EnumValuesAt_returns_null_for_the_steps_actual_nested_OutcomeFrom_path()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        // This is the exact bug the review caught: EnumValuesAt("$.score.Decision") does NOT resolve,
        // because Output's schema has Decision at ROOT, not nested under "score" -- that nesting only
        // exists in the post-WriteOutput workflow document, not in the bare TOutput schema. This is why
        // EnumValuesForOutcome exists.
        schema.EnumValuesAt("$.score.Decision").Should().BeNull();
    }

    [Fact]
    public void EnumValuesAt_returns_null_for_a_non_enum_property()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        schema.EnumValuesAt("$.Reason").Should().BeNull();
    }

    [Fact]
    public void EnumValuesAt_returns_null_for_a_path_that_does_not_resolve()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        schema.EnumValuesAt("$.NoSuchProperty").Should().BeNull();
    }

    [Fact]
    public void EnumValuesAt_rejects_a_bare_dollar_with_the_same_directive_message_shape_as_SchemaStep()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(ApprovalStep));

        var act = () => schema.EnumValuesAt("$");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*selects the whole document*");
    }

    // ------------------------------------------------------------------------------------------
    // EnumValuesForOutcome / IsRoutingEnumStringSerialized: relativize against OutputPath -- the
    // method Task 9b actually calls (Critical finding C1 from the review).
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void EnumValuesForOutcome_resolves_the_canonical_nested_OutputPath_OutcomeFrom_pattern()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(ApprovalStep));

        var values = schema.EnumValuesForOutcome("$.score", "$.score.Decision");

        values.Should().NotBeNull();
        values!.Should().BeEquivalentTo("Approve", "Reject", "Escalate");
    }

    [Fact]
    public void EnumValuesForOutcome_resolves_the_root_merge_case_with_null_OutputPath()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(RootMergeStep));

        var values = schema.EnumValuesForOutcome(null, "$.Decision");

        values.Should().NotBeNull();
        values!.Should().BeEquivalentTo("Approve", "Reject", "Escalate");
    }

    [Fact]
    public void EnumValuesForOutcome_returns_null_when_OutcomeFrom_falls_outside_the_OutputPath_region()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(ApprovalStep));

        // OutcomeFrom reads a field entirely outside this step's own output region -- correctly
        // unvalidatable against this step's output schema.
        schema.EnumValuesForOutcome("$.score", "$.somethingElse.Decision").Should().BeNull();
    }

    [Fact]
    public void EnumValuesForOutcome_returns_null_when_OutcomeFrom_equals_OutputPath_exactly()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(ApprovalStep));

        // OutcomeFrom selects the whole TOutput object, not a property within it -- nothing enum-shaped
        // to resolve.
        schema.EnumValuesForOutcome("$.score", "$.score").Should().BeNull();
    }

    [Fact]
    public void EnumValuesForOutcome_returns_null_for_a_numeric_serialized_routing_enum()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(NumericDecisionStep));

        // Decision resolves and IS an enum, but it's numeric-serialized -- EnumValuesForOutcome must
        // not hand back string names that won't match the runtime's numeric emission.
        schema.EnumValuesForOutcome("$.score", "$.score.Decision").Should().BeNull();
    }

    [Fact]
    public void IsRoutingEnumStringSerialized_distinguishes_string_from_numeric_from_no_enum_at_all()
    {
        var provider = new StepSchemaProvider();

        var stringSchema = provider.GetSchema(typeof(ApprovalStep));
        stringSchema.IsRoutingEnumStringSerialized("$.score", "$.score.Decision").Should().BeTrue();

        var numericSchema = provider.GetSchema(typeof(NumericDecisionStep));
        numericSchema.IsRoutingEnumStringSerialized("$.score", "$.score.Decision").Should().BeFalse();

        // Reason is not an enum at all -- nothing to report.
        stringSchema.IsRoutingEnumStringSerialized("$.score", "$.score.Reason").Should().BeNull();

        // Outside the OutputPath region entirely.
        stringSchema.IsRoutingEnumStringSerialized("$.score", "$.elsewhere.Decision").Should().BeNull();
    }

    // ------------------------------------------------------------------------------------------
    // THE CONSISTENCY RULE: the schema's enum values, resolved the way Task 9b will actually resolve
    // them (EnumValuesForOutcome, relative to OutputPath), must equal the ACTUAL runtime-emitted string
    // -- computed the same way SchemaStep.WriteOutput + OutcomeFrom does: JObject.FromObject(output) at
    // OutputPath, then select OutcomeFrom off the FULL resulting document.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Decision_enum_schema_values_match_the_actual_runtime_emitted_JSON_at_the_nested_OutputPath_location()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(ApprovalStep));

        var output = new ApprovalOutput(ApprovalDecision.Approve, "looks fine");

        // Reproduces exactly what SchemaStep does for this step (OutputPath = "$.score", OutcomeFrom =
        // "$.score.Decision"): WriteOutput places the output DTO at "$.score" via JToken.FromObject
        // (no explicit serializer -- Newtonsoft's default), then OutcomeFrom selects "$.score.Decision"
        // off the FULL post-output document.
        var data = new JObject();
        data["score"] = JToken.FromObject(output);
        var runtimeEmitted = data.SelectToken("score.Decision")!;
        runtimeEmitted.Type.Should().Be(JTokenType.String);
        var runtimeEmittedValue = runtimeEmitted.Value<string>();

        var schemaEnumValues = schema.EnumValuesForOutcome("$.score", "$.score.Decision");

        schemaEnumValues.Should().NotBeNull();
        schemaEnumValues.Should().Contain(runtimeEmittedValue);
        runtimeEmittedValue.Should().Be("Approve");
    }

    // ------------------------------------------------------------------------------------------
    // Fail-fast for a non-SchemaStep Type; caching.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void GetSchema_throws_naming_the_type_when_it_is_not_a_SchemaStep_subtype()
    {
        var provider = new StepSchemaProvider();

        var act = () => provider.GetSchema(typeof(NotAStep));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(NotAStep).FullName}*");
    }

    [Fact]
    public void GetSchema_caches_and_returns_the_same_instance_on_repeat_calls()
    {
        var provider = new StepSchemaProvider();

        var first = provider.GetSchema(typeof(ApprovalStep));
        var second = provider.GetSchema(typeof(ApprovalStep));

        second.Should().BeSameAs(first);
    }
}
