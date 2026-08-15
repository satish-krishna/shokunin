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
/// at runtime (<see cref="Decision_enum_schema_values_match_the_actual_runtime_emitted_JSON"/>).
/// </summary>
public class StepSchemaTests
{
    // ------------------------------------------------------------------------------------------
    // Test DTOs: TOutput has a routing enum ("Decision") marked string-serialized -- the v1
    // contract StepSchema's remarks document (see task-9a-brief.md's consistency rule).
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
    // EnumValuesAt resolves the routing enum's string names.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void EnumValuesAt_resolves_the_routing_enum_property_to_its_string_names()
    {
        var provider = new StepSchemaProvider();

        var schema = provider.GetSchema(typeof(ApprovalStep));

        var values = schema.EnumValuesAt("$.Decision");

        values.Should().NotBeNull();
        values!.Should().BeEquivalentTo("Approve", "Reject", "Escalate");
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

    // ------------------------------------------------------------------------------------------
    // THE CONSISTENCY RULE: the schema's enum values must equal the ACTUAL runtime-emitted string
    // -- computed the same way SchemaStep.WriteOutput does (JObject.FromObject(output), no explicit
    // serializer settings, Newtonsoft's default serializer).
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Decision_enum_schema_values_match_the_actual_runtime_emitted_JSON()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(ApprovalStep));

        var output = new ApprovalOutput(ApprovalDecision.Approve, "looks fine");

        // The exact call SchemaStep.WriteOutput makes when OutputPath is set: JToken.FromObject(output)
        // with NO explicit serializer -- Newtonsoft's JsonSerializer.CreateDefault(). Only a
        // [JsonConverter(typeof(StringEnumConverter))] on the enum itself (as ApprovalDecision carries)
        // makes this a string; otherwise it would be numeric.
        var runtimeEmitted = JToken.FromObject(output)["Decision"]!;
        runtimeEmitted.Type.Should().Be(JTokenType.String);
        var runtimeEmittedValue = runtimeEmitted.Value<string>();

        var schemaEnumValues = schema.EnumValuesAt("$.Decision");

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
