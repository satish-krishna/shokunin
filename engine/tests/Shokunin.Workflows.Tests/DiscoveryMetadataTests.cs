using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Metadata;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

public sealed class DiscoveryMetadataTests
{
    public enum ReviewDecision { Approve, Reject, Escalate }

    public enum NumericCode { One = 1, Two = 2 }

    public sealed record NestedDecision(ReviewDecision InnerDecision);

    public sealed class RecursiveNode
    {
        public ReviewDecision Status { get; set; }
        public RecursiveNode? Child { get; set; }
    }

    public sealed record ComplexOutput(
        ReviewDecision Decision,
        NestedDecision Nested,
        [property: JsonConverter(typeof(JsonNumberEnumConverter<NumericCode>))]
        NumericCode Code,
        RecursiveNode? Tree);

    public sealed record DummyInput(string Id);

    public sealed class DocumentedStep : SchemaStep<DummyInput, ComplexOutput>, IStepMetadata
    {
        public static StepMetadata Metadata { get; } = new(
            DisplayName: "Documented Step",
            Description: "Evaluates input and emits structured enum outcomes.",
            Category: "Review",
            Tags: ["review", "approval"],
            Version: "1.2.0",
            Icon: "check-circle",
            DefaultOutcomePath: "$.decision");

        // Throws if ever constructed during metadata resolution — proves zero-instantiation discovery.
        public DocumentedStep(string requiredDiDependency)
        {
            throw new InvalidOperationException("Constructor must not be invoked during metadata resolution.");
        }

        protected override Task<ComplexOutput> Execute(DummyInput input, IStepExecutionContext ctx) =>
            throw new NotSupportedException();
    }

    public sealed class UndocumentedStep : StepBody
    {
        public override ExecutionResult Run(IStepExecutionContext context) => ExecutionResult.Next();
    }

    [Fact]
    public void StepMetadataResolver_reads_static_metadata_without_instantiating_DI_step()
    {
        var metadata = StepMetadataResolver.ResolveRequired(typeof(DocumentedStep), "documented");

        metadata.DisplayName.Should().Be("Documented Step");
        metadata.Category.Should().Be("Review");
        metadata.Tags.Should().BeEquivalentTo(["review", "approval"]);
        metadata.DefaultOutcomePath.Should().Be("$.decision");
        StepMetadataResolver.IsSchemaStepType(typeof(DocumentedStep)).Should().BeTrue();
    }

    [Fact]
    public void StepTypeRegistry_rejects_step_missing_IStepMetadata()
    {
        var act = () => new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["raw"] = typeof(UndocumentedStep),
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*does not implement IStepMetadata*");
    }

    [Fact]
    public void StepTypeRegistry_accepts_explicit_StepRegistration_for_third_party_IStepBody()
    {
        var reg = new StepRegistration(
            "third-party",
            typeof(UndocumentedStep),
            new StepMetadata("Third Party", "External step body.", "External"),
            IsSchemaStep: true); // deliberately wrong to verify registry normalizes from CLR Type

        var registry = new StepTypeRegistry([reg]);

        registry.TryGetRegistration("third-party", out var resolved).Should().BeTrue();
        resolved!.IsSchemaStep.Should().BeFalse();
        resolved.Metadata.DisplayName.Should().Be("Third Party");
        registry.GetAll().Should().ContainSingle(r => r.LogicalName == "third-party");
    }

    [Theory]
    [InlineData("foreach")]
    [InlineData("IF")]
    [InlineData("waitFor")]
    [InlineData("publishEvent")]
    [InlineData("delay")]
    [InlineData("while")]
    [InlineData("parallel")]
    [InlineData("recur")]
    [InlineData("schedule")]
    public void StepTypeRegistry_rejects_reserved_built_in_shape_keys(string reservedName)
    {
        var act = () => new StepTypeRegistry(new Dictionary<string, Type>
        {
            [reservedName] = typeof(DocumentedStep),
        });

        act.Should().Throw<ArgumentException>()
            .WithMessage("*reserved built-in workflow step shape*");
    }

    [Fact]
    public void StepMetadataValidator_rejects_invalid_metadata_fields()
    {
        var blankName = () => StepMetadataValidator.Validate(new StepMetadata(" ", "Desc", "Cat"), "s");
        blankName.Should().Throw<InvalidOperationException>().WithMessage("*DisplayName*");

        var blankDesc = () => StepMetadataValidator.Validate(new StepMetadata("Name", "", "Cat"), "s");
        blankDesc.Should().Throw<InvalidOperationException>().WithMessage("*Description*");

        var blankCat = () => StepMetadataValidator.Validate(new StepMetadata("Name", "Desc", " "), "s");
        blankCat.Should().Throw<InvalidOperationException>().WithMessage("*Category*");

        var dupTag = () => StepMetadataValidator.Validate(new StepMetadata("Name", "Desc", "Cat", Tags: ["a", "A"]), "s");
        dupTag.Should().Throw<InvalidOperationException>().WithMessage("*duplicate tag*");

        var badDeprecation = () => StepMetadataValidator.Validate(
            new StepMetadata("Name", "Desc", "Cat", Deprecated: false, DeprecationReason: "use v2"), "s");
        badDeprecation.Should().Throw<InvalidOperationException>().WithMessage("*DeprecationReason*");
    }

    [Fact]
    public void StepSchema_ExtractOutputEnumFields_finds_direct_nested_and_recursive_string_enums_and_skips_numeric()
    {
        var provider = new StepSchemaProvider();
        var schema = provider.GetSchema(typeof(DocumentedStep));

        var fields = schema.ExtractOutputEnumFields();

        fields.Should().Contain(f => f.Path == "$.decision" && f.Values.SequenceEqual(new[] { "approve", "reject", "escalate" }));
        fields.Should().Contain(f => f.Path == "$.nested.innerDecision" && f.Values.SequenceEqual(new[] { "approve", "reject", "escalate" }));
        fields.Should().Contain(f => f.Path == "$.tree.status" && f.Values.SequenceEqual(new[] { "approve", "reject", "escalate" }));
        fields.Should().NotContain(f => f.Path.Contains("code", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BinderRegistry_exposes_default_and_registered_languages()
    {
        IBinderRegistry registry = new BinderRegistry();

        registry.DefaultLanguage.Should().Be("jsonpath");
        registry.GetRegisteredLanguages().Should().BeEquivalentTo(["jmespath", "jsonpath"]);
    }

    [Fact]
    public void BuiltInStepShapeCatalog_covers_all_nine_loader_shapes_with_config_schemas()
    {
        var catalog = BuiltInStepShapeCatalog.Default;
        var expectedKeys = new[]
        {
            "foreach", "if", "while", "parallel", "delay", "recur", "schedule", "waitFor", "publishEvent",
        };

        catalog.GetAll().Select(s => s.ShapeKey).Should().BeEquivalentTo(expectedKeys);
        foreach (var shape in catalog.GetAll())
        {
            shape.DisplayName.Should().NotBeNullOrWhiteSpace();
            shape.Description.Should().NotBeNullOrWhiteSpace();
            shape.Category.Should().NotBeNullOrWhiteSpace();
            shape.ConfigSchema.Should().NotBeNull();
            shape.ConfigSchema["type"]?.GetValue<string>().Should().Be("object");
        }

        catalog.TryGet("waitFor", out var waitFor).Should().BeTrue();
        waitFor!.SupportsOutputPath.Should().BeTrue();
        waitFor.IsContainer.Should().BeFalse();

        catalog.TryGet("if", out var ifShape).Should().BeTrue();
        ifShape!.IsContainer.Should().BeTrue();
        ifShape.AllowsBodyWriteBack.Should().BeTrue();

        catalog.TryGet("foreach", out var foreachShape).Should().BeTrue();
        foreachShape!.IsContainer.Should().BeTrue();
        foreachShape.AllowsBodyWriteBack.Should().BeFalse();
    }

    [Fact]
    public void Loader_requires_workflow_metadata_and_validates_emitted_events_and_schemas()
    {
        var services = new ServiceCollection();
        services.AddTransient<UndocumentedStep>();
        var sp = services.BuildServiceProvider();
        var loader = new ShokuninDefinitionLoader(
            new StepTypeRegistry(Array.Empty<StepRegistration>()),
            new StepErrorPolicyStore(),
            new StepSchemaProvider(),
            new BinderRegistry(),
            sp.GetRequiredService<IServiceProviderIsService>());

        // Missing metadata fails fast.
        var missingMetaJson = """
            {
              "id": "no-meta",
              "version": 1,
              "steps": [{ "id": "s1", "stepType": "noop", "delay": "00:00:01" }]
            }
            """;
        var missingAct = () => loader.Load(missingMetaJson);
        missingAct.Should().Throw<Exception>();

        // Reserved activity.* emitted event fails fast.
        var reservedEvtJson = """
            {
              "id": "reserved-evt",
              "version": 1,
              "metadata": {
                "displayName": "Bad",
                "description": "Tries to declare reserved event.",
                "category": "Test",
                "emittedEvents": [{ "event": "activity.failed" }]
              },
              "steps": [{ "id": "s1", "stepType": "noop", "delay": "00:00:01" }]
            }
            """;
        var reservedAct = () => loader.Load(reservedEvtJson);
        reservedAct.Should().Throw<InvalidOperationException>()
            .WithMessage("*reserved 'activity.' prefix*");

        // Invalid JSON Schema on inputSchema fails fast.
        var badSchemaJson = """
            {
              "id": "bad-schema",
              "version": 1,
              "metadata": {
                "displayName": "Bad Schema",
                "description": "Has invalid inputSchema.",
                "category": "Test",
                "inputSchema": { "type": 123 }
              },
              "steps": [{ "id": "s1", "stepType": "noop", "delay": "00:00:01" }]
            }
            """;
        var badSchemaAct = () => loader.Load(badSchemaJson);
        badSchemaAct.Should().Throw<InvalidOperationException>()
            .WithMessage("*metadata.inputSchema*not a valid JSON Schema*");

        // Valid full metadata succeeds.
        var validJson = """
            {
              "id": "good-wf",
              "version": 1,
              "metadata": {
                "displayName": "Good Workflow",
                "description": "A valid workflow with schemas and emitted events.",
                "category": "CI",
                "tags": ["ci", "build"],
                "inputSchema": { "type": "object", "properties": { "repo": { "type": "string" } } },
                "outputSchema": { "type": "object", "properties": { "event": { "type": "string" } } },
                "emittedEvents": [
                  {
                    "event": "build.succeeded",
                    "description": "Build passed.",
                    "payloadSchema": { "type": "object", "properties": { "sha": { "type": "string" } } }
                  }
                ]
              },
              "steps": [{ "id": "s1", "stepType": "noop", "delay": "00:00:01" }]
            }
            """;
        var loaded = loader.Load(validJson);
        loaded.Id.Should().Be("good-wf");
    }
}
