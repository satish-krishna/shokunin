using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Schemas;

namespace Shokunin.Modules.Discovery.Domain;

public enum StepKind
{
    SchemaStep,
    CustomStep,
    BuiltIn,
}

public sealed record StepCapabilities(
    bool IsContainer,
    bool AllowsBodyWriteBack,
    bool SupportsInputPath,
    bool SupportsOutputPath,
    bool SupportsNext,
    bool SupportsOutcomes,
    bool SupportsOnError);

public sealed record StepDescriptor(
    string LogicalName,
    StepKind Kind,
    string DisplayName,
    string Description,
    string Category,
    IReadOnlyList<string> Tags,
    string? Version,
    string? Icon,
    string? DocumentationUrl,
    bool Deprecated,
    string? DeprecationReason,
    StepCapabilities Capabilities,
    JsonObject? InputSchema,
    JsonObject? OutputSchema,
    JsonObject? ConfigSchema,
    IReadOnlyList<StepOutputEnumField> OutputEnumFields,
    string? DefaultOutcomePath,
    IReadOnlyDictionary<string, string> Extensions);

public sealed record StepDiscoveryQuery(
    StepKind? Kind = null,
    string? Category = null,
    string? Tag = null,
    string? Search = null,
    bool IncludeDeprecated = false,
    bool IncludeSchemas = false);

public enum WorkflowSource
{
    Catalog,
    Code,
}

public sealed record WorkflowEmittedEventDescriptor(
    string Event,
    string? Description,
    JsonObject? PayloadSchema);

public sealed record WorkflowSummaryDescriptor(
    string Id,
    int? CatalogVersion,
    int DefinitionVersion,
    WorkflowSource Source,
    string Status,
    string DisplayName,
    string Description,
    string Category,
    IReadOnlyList<string> Tags,
    string InputLanguage,
    IReadOnlyList<WorkflowEmittedEventDescriptor> EmittedEvents,
    IReadOnlyList<string> ReferencedStepTypes,
    IReadOnlyList<string> MissingStepTypes,
    int StepCount,
    DateTime? CreatedUtc);

public sealed record WorkflowDetailDescriptor(
    string Id,
    int? CatalogVersion,
    int DefinitionVersion,
    WorkflowSource Source,
    string Status,
    string DisplayName,
    string Description,
    string Category,
    IReadOnlyList<string> Tags,
    string InputLanguage,
    IReadOnlyList<WorkflowEmittedEventDescriptor> EmittedEvents,
    JsonObject? InputSchema,
    JsonObject? OutputSchema,
    IReadOnlyList<string> ReferencedStepTypes,
    IReadOnlyList<string> MissingStepTypes,
    int StepCount,
    DateTime? CreatedUtc);

public sealed record WorkflowDiscoveryQuery(
    string? Search = null,
    string? Category = null,
    string? Tag = null,
    WorkflowSource? Source = null,
    bool IncludeDeprecated = false,
    string? AfterId = null,
    int Limit = 50);

public sealed record WorkflowDiscoveryPage(
    IReadOnlyList<WorkflowSummaryDescriptor> Items,
    string? NextId);

public sealed record ExpressionLanguagesDescriptor(
    string Default,
    IReadOnlyList<string> Supported);

public sealed record SystemEventDescriptor(
    string Event,
    string Description);

public sealed record StatechartConventionsDescriptor(
    string GuardLanguage,
    string ReservedEventPrefix,
    IReadOnlyList<SystemEventDescriptor> SystemEvents);

public sealed record CapabilitiesDescriptor(
    ExpressionLanguagesDescriptor ExpressionLanguages,
    StatechartConventionsDescriptor Statechart);
