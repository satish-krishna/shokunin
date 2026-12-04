using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Json;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Tests for <see cref="StepSchemaProvider"/> on .NET's built-in <c>JsonSchemaExporter</c>
/// sharing <see cref="ShokuninJsonOptions.Default"/> (global <c>camelCase</c> + strict string-only
/// enums).
/// </summary>
public class StepSchemaTests
{
    public record ApprovalInput(string OrderId, int Amount);

    // Unattributed enum: automatically serialized as camelCase strings by ShokuninJsonOptions.Default.
    public enum ApprovalDecision
    {
        Approve,
        Reject,
        Escalate,
    }

    public record ApprovalOutput(ApprovalDecision Decision, string? Reason);

    public class ApprovalStep : SchemaStep<ApprovalInput, ApprovalOutput>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("ApprovalStep", "Test step ApprovalStep.", "Test");

        public ApprovalStep()
        {
            OutputPath = "$.score";
            OutcomeFrom = "$.score.decision";
        }

        protected override Task<ApprovalOutput> Execute(ApprovalInput input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new ApprovalOutput(ApprovalDecision.Approve, "looks fine"));
        }
    }

    // Explicitly overridden to numeric serialization via a custom converter -- proves
    // IsRoutingEnumStringSerialized / EnumValuesForOutcome still detect and reject numeric enums
    // even when global string-enum conversion is active.
    private sealed class NumericDecisionConverter : JsonConverter<ExplicitNumericDecision>
    {
        public override ExplicitNumericDecision Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            (ExplicitNumericDecision)reader.GetInt32();

        public override void Write(Utf8JsonWriter writer, ExplicitNumericDecision value, JsonSerializerOptions options) =>
            writer.WriteNumberValue((int)value);
    }

    public enum ExplicitNumericDecision
    {
        Approve,
        Reject,
    }

    public record NumericOutput(
        [property: JsonConverter(typeof(NumericDecisionConverter))] ExplicitNumericDecision Decision,
        string? Reason);

    public class NumericDecisionStep : SchemaStep<ApprovalInput, NumericOutput>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("NumericDecisionStep", "Test step NumericDecisionStep.", "Test");

        public NumericDecisionStep()
        {
            OutputPath = "$.score";
            OutcomeFrom = "$.score.decision";
        }

        protected override Task<NumericOutput> Execute(ApprovalInput input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new NumericOutput(ExplicitNumericDecision.Approve, "looks fine"));
        }
    }

    public class RootMergeStep : SchemaStep<ApprovalInput, ApprovalOutput>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("RootMergeStep", "Test step RootMergeStep.", "Test");

        public RootMergeStep()
        {
            OutcomeFrom = "$.decision";
        }

        protected override Task<ApprovalOutput> Execute(ApprovalInput input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new ApprovalOutput(ApprovalDecision.Approve, "looks fine"));
        }
    }

    private sealed class NotAStep
    {
    }

    [Fact]
    public void GetSchema_reflects_TInput_and_TOutput_shape_in_camelCase()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        var inputProps = schema.Input["properties"]!.AsObject();
        inputProps.Select(p => p.Key).Should().BeEquivalentTo("orderId", "amount");
        inputProps["orderId"]!["type"]!.GetValue<string>().Should().Be("string");
        inputProps["amount"]!["type"]!.GetValue<string>().Should().Be("integer");

        var outputProps = schema.Output["properties"]!.AsObject();
        outputProps.Select(p => p.Key).Should().BeEquivalentTo("decision", "reason");
    }

    [Fact]
    public void EnumValuesAt_resolves_the_routing_enum_property_directly_against_Output_root()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        var values = schema.EnumValuesAt("$.decision");

        values.Should().NotBeNull();
        values!.Should().BeEquivalentTo("approve", "reject", "escalate");
    }

    [Fact]
    public void EnumValuesAt_returns_null_for_the_steps_actual_nested_OutcomeFrom_path()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        schema.EnumValuesAt("$.score.decision").Should().BeNull();
    }

    [Fact]
    public void EnumValuesAt_returns_null_for_a_non_enum_property()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        schema.EnumValuesAt("$.reason").Should().BeNull();
    }

    [Fact]
    public void EnumValuesAt_returns_null_for_a_path_that_does_not_resolve()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        schema.EnumValuesAt("$.noSuchProperty").Should().BeNull();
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

    [Fact]
    public void EnumValuesForOutcome_resolves_the_canonical_nested_OutputPath_OutcomeFrom_pattern()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(ApprovalStep));

        var values = schema.EnumValuesForOutcome("$.score", "$.score.decision");

        values.Should().NotBeNull();
        values!.Should().BeEquivalentTo("approve", "reject", "escalate");
    }

    [Fact]
    public void EnumValuesForOutcome_resolves_the_root_merge_case_with_null_OutputPath()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(RootMergeStep));

        var values = schema.EnumValuesForOutcome(null, "$.decision");

        values.Should().NotBeNull();
        values!.Should().BeEquivalentTo("approve", "reject", "escalate");
    }

    [Fact]
    public void EnumValuesForOutcome_returns_null_when_OutcomeFrom_falls_outside_the_OutputPath_region()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(ApprovalStep));

        schema.EnumValuesForOutcome("$.score", "$.somethingElse.decision").Should().BeNull();
    }

    [Fact]
    public void EnumValuesForOutcome_returns_null_when_OutcomeFrom_equals_OutputPath_exactly()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(ApprovalStep));

        schema.EnumValuesForOutcome("$.score", "$.score").Should().BeNull();
    }

    [Fact]
    public void EnumValuesForOutcome_returns_null_for_a_numeric_serialized_routing_enum()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(NumericDecisionStep));

        schema.EnumValuesForOutcome("$.score", "$.score.decision").Should().BeNull();
    }

    [Fact]
    public void IsRoutingEnumStringSerialized_distinguishes_string_from_numeric_from_no_enum_at_all()
    {
        var provider = new StepSchemaProvider();

        var stringSchema = provider.GetSchema(typeof(ApprovalStep));
        stringSchema.IsRoutingEnumStringSerialized("$.score", "$.score.decision").Should().BeTrue();

        var numericSchema = provider.GetSchema(typeof(NumericDecisionStep));
        numericSchema.IsRoutingEnumStringSerialized("$.score", "$.score.decision").Should().BeFalse();

        stringSchema.IsRoutingEnumStringSerialized("$.score", "$.score.reason").Should().BeNull();
        stringSchema.IsRoutingEnumStringSerialized("$.score", "$.elsewhere.decision").Should().BeNull();
    }

    [Fact]
    public void Decision_enum_schema_values_match_the_actual_runtime_emitted_JSON_at_the_nested_OutputPath_location()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(ApprovalStep));

        var output = new ApprovalOutput(ApprovalDecision.Approve, "looks fine");

        var data = new JsonObject
        {
            ["score"] = JsonSerializer.SerializeToNode(output, ShokuninJsonOptions.Default),
        };
        var selected = new JsonPathBinder().Select(data, "$.score.decision");
        selected.Found.Should().BeTrue();
        selected.Value!.GetValueKind().Should().Be(JsonValueKind.String);
        var runtimeEmittedValue = selected.Value.GetValue<string>();

        var schemaEnumValues = schema.EnumValuesForOutcome("$.score", "$.score.decision");

        schemaEnumValues.Should().NotBeNull();
        schemaEnumValues.Should().Contain(runtimeEmittedValue);
        runtimeEmittedValue.Should().Be("approve");
    }

    [Fact]
    public void GetSchema_throws_naming_the_type_when_it_is_not_a_SchemaStep_subtype()
    {
        var provider = new StepSchemaProvider();

        var act = () => provider.GetSchema(typeof(NotAStep));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(NotAStep).FullName}*");
    }

    [Fact]
    public void GetSchema_caches_the_generated_StepSchema_per_type()
    {
        var provider = new StepSchemaProvider();

        var first = provider.GetSchema(typeof(ApprovalStep));
        var second = provider.GetSchema(typeof(ApprovalStep));

        second.Should().BeSameAs(first);
    }
}
