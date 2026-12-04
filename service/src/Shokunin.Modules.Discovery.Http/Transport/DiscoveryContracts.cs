using System;
using System.Collections.Generic;
using System.Linq;
using Shokunin.Modules.Discovery.Domain;

namespace Shokunin.Modules.Discovery.Transport;

public sealed class ListDiscoveryStepsRequest
{
    /// <summary>Optional filter: "schemaStep", "customStep", or "builtIn".</summary>
    public string? Kind { get; set; }

    public string? Category { get; set; }

    public string? Tag { get; set; }

    public string? Search { get; set; }

    public bool? IncludeDeprecated { get; set; }

    public bool? IncludeSchemas { get; set; }
}

public sealed class GetDiscoveryStepRequest
{
    public string LogicalName { get; set; } = "";
}

public sealed class StepCapabilitiesResponse
{
    public bool IsContainer { get; set; }
    public bool AllowsBodyWriteBack { get; set; }
    public bool SupportsInputPath { get; set; }
    public bool SupportsOutputPath { get; set; }
    public bool SupportsNext { get; set; }
    public bool SupportsOutcomes { get; set; }
    public bool SupportsOnError { get; set; }

    public static StepCapabilitiesResponse From(StepCapabilities c) => new()
    {
        IsContainer = c.IsContainer,
        AllowsBodyWriteBack = c.AllowsBodyWriteBack,
        SupportsInputPath = c.SupportsInputPath,
        SupportsOutputPath = c.SupportsOutputPath,
        SupportsNext = c.SupportsNext,
        SupportsOutcomes = c.SupportsOutcomes,
        SupportsOnError = c.SupportsOnError,
    };
}

public sealed class StepOutputEnumFieldResponse
{
    public string Path { get; set; } = "";
    public string[] Values { get; set; } = [];
}

public sealed class DiscoveryStepResponse
{
    public string LogicalName { get; set; } = "";
    public string Kind { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public string[] Tags { get; set; } = [];
    public string? Version { get; set; }
    public string? Icon { get; set; }
    public string? DocumentationUrl { get; set; }
    public bool Deprecated { get; set; }
    public string? DeprecationReason { get; set; }
    public StepCapabilitiesResponse Capabilities { get; set; } = new();
    public Dictionary<string, object?>? InputSchema { get; set; }
    public Dictionary<string, object?>? OutputSchema { get; set; }
    public Dictionary<string, object?>? ConfigSchema { get; set; }
    public StepOutputEnumFieldResponse[] OutputEnumFields { get; set; } = [];
    public string? DefaultOutcomePath { get; set; }
    public Dictionary<string, string> Extensions { get; set; } = new();

    public static DiscoveryStepResponse From(StepDescriptor d) => new()
    {
        LogicalName = d.Kind switch
        {
            _ => d.LogicalName,
        },
        Kind = d.Kind switch
        {
            StepKind.SchemaStep => "schemaStep",
            StepKind.CustomStep => "customStep",
            StepKind.BuiltIn => "builtIn",
            _ => d.Kind.ToString(),
        },
        DisplayName = d.DisplayName,
        Description = d.Description,
        Category = d.Category,
        Tags = d.Tags.ToArray(),
        Version = d.Version,
        Icon = d.Icon,
        DocumentationUrl = d.DocumentationUrl,
        Deprecated = d.Deprecated,
        DeprecationReason = d.DeprecationReason,
        Capabilities = StepCapabilitiesResponse.From(d.Capabilities),
        InputSchema = JsonSchemaWireConverter.ToDictionary(d.InputSchema),
        OutputSchema = JsonSchemaWireConverter.ToDictionary(d.OutputSchema),
        ConfigSchema = JsonSchemaWireConverter.ToDictionary(d.ConfigSchema),
        OutputEnumFields = d.OutputEnumFields
            .Select(f => new StepOutputEnumFieldResponse { Path = f.Path, Values = f.Values.ToArray() })
            .ToArray(),
        DefaultOutcomePath = d.DefaultOutcomePath,
        Extensions = new Dictionary<string, string>(d.Extensions),
    };
}

public sealed class ListDiscoveryStepsResponse
{
    public DiscoveryStepResponse[] Items { get; set; } = [];
}

public sealed class ListDiscoveryWorkflowsRequest
{
    public string? Search { get; set; }
    public string? Category { get; set; }
    public string? Tag { get; set; }

    /// <summary>Optional filter: "catalog" or "code".</summary>
    public string? Source { get; set; }

    public bool? IncludeDeprecated { get; set; }
    public string? Cursor { get; set; }
    public int? Limit { get; set; }
}

public sealed class GetDiscoveryWorkflowRequest
{
    public string Id { get; set; } = "";
    public int? Version { get; set; }
}

public sealed class WorkflowEmittedEventResponse
{
    public string Event { get; set; } = "";
    public string? Description { get; set; }
    public Dictionary<string, object?>? PayloadSchema { get; set; }

    public static WorkflowEmittedEventResponse From(WorkflowEmittedEventDescriptor e) => new()
    {
        Event = e.Event,
        Description = e.Description,
        PayloadSchema = JsonSchemaWireConverter.ToDictionary(e.PayloadSchema),
    };
}

public sealed class DiscoveryWorkflowSummaryResponse
{
    public string Id { get; set; } = "";
    public int? CatalogVersion { get; set; }
    public int DefinitionVersion { get; set; }
    public string Source { get; set; } = "";
    public string Status { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public string[] Tags { get; set; } = [];
    public string InputLanguage { get; set; } = "";
    public WorkflowEmittedEventResponse[] EmittedEvents { get; set; } = [];
    public string[] ReferencedStepTypes { get; set; } = [];
    public string[] MissingStepTypes { get; set; } = [];
    public int StepCount { get; set; }
    public DateTime? CreatedUtc { get; set; }

    public static DiscoveryWorkflowSummaryResponse From(WorkflowSummaryDescriptor w) => new()
    {
        Id = w.Id,
        CatalogVersion = w.CatalogVersion,
        DefinitionVersion = w.DefinitionVersion,
        Source = w.Source == WorkflowSource.Catalog ? "catalog" : "code",
        Status = w.Status,
        DisplayName = w.DisplayName,
        Description = w.Description,
        Category = w.Category,
        Tags = w.Tags.ToArray(),
        InputLanguage = w.InputLanguage,
        EmittedEvents = w.EmittedEvents.Select(WorkflowEmittedEventResponse.From).ToArray(),
        ReferencedStepTypes = w.ReferencedStepTypes.ToArray(),
        MissingStepTypes = w.MissingStepTypes.ToArray(),
        StepCount = w.StepCount,
        CreatedUtc = w.CreatedUtc,
    };
}

public sealed class ListDiscoveryWorkflowsResponse
{
    public DiscoveryWorkflowSummaryResponse[] Items { get; set; } = [];
    public string? NextCursor { get; set; }
}

public sealed class DiscoveryWorkflowDetailResponse
{
    public string Id { get; set; } = "";
    public int? CatalogVersion { get; set; }
    public int DefinitionVersion { get; set; }
    public string Source { get; set; } = "";
    public string Status { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public string[] Tags { get; set; } = [];
    public string InputLanguage { get; set; } = "";
    public WorkflowEmittedEventResponse[] EmittedEvents { get; set; } = [];
    public Dictionary<string, object?>? InputSchema { get; set; }
    public Dictionary<string, object?>? OutputSchema { get; set; }
    public string[] ReferencedStepTypes { get; set; } = [];
    public string[] MissingStepTypes { get; set; } = [];
    public int StepCount { get; set; }
    public DateTime? CreatedUtc { get; set; }

    public static DiscoveryWorkflowDetailResponse From(WorkflowDetailDescriptor w) => new()
    {
        Id = w.Id,
        CatalogVersion = w.CatalogVersion,
        DefinitionVersion = w.DefinitionVersion,
        Source = w.Source == WorkflowSource.Catalog ? "catalog" : "code",
        Status = w.Status,
        DisplayName = w.DisplayName,
        Description = w.Description,
        Category = w.Category,
        Tags = w.Tags.ToArray(),
        InputLanguage = w.InputLanguage,
        EmittedEvents = w.EmittedEvents.Select(WorkflowEmittedEventResponse.From).ToArray(),
        InputSchema = JsonSchemaWireConverter.ToDictionary(w.InputSchema),
        OutputSchema = JsonSchemaWireConverter.ToDictionary(w.OutputSchema),
        ReferencedStepTypes = w.ReferencedStepTypes.ToArray(),
        MissingStepTypes = w.MissingStepTypes.ToArray(),
        StepCount = w.StepCount,
        CreatedUtc = w.CreatedUtc,
    };
}

/// <summary>Carries an optional query parameter so FastEndpoints OpenAPI generation builds a valid
/// request schema (avoiding the zero-property GET DTO limitation).</summary>
public sealed class GetDiscoveryCapabilitiesRequest
{
    /// <summary>Optional filter: omit for full capabilities, or pass "expressionLanguages" or "statechart".</summary>
    public string? Section { get; set; }
}

public sealed class ExpressionLanguagesResponse
{
    public string Default { get; set; } = "";
    public string[] Supported { get; set; } = [];
}

public sealed class SystemEventResponse
{
    public string Event { get; set; } = "";
    public string Description { get; set; } = "";
}

public sealed class StatechartConventionsResponse
{
    public string GuardLanguage { get; set; } = "";
    public string ReservedEventPrefix { get; set; } = "";
    public SystemEventResponse[] SystemEvents { get; set; } = [];
}

public sealed class DiscoveryCapabilitiesResponse
{
    public ExpressionLanguagesResponse? ExpressionLanguages { get; set; }
    public StatechartConventionsResponse? Statechart { get; set; }

    public static DiscoveryCapabilitiesResponse From(CapabilitiesDescriptor c, string? section = null)
    {
        var includeLanguages = string.IsNullOrWhiteSpace(section)
            || string.Equals(section, "expressionLanguages", StringComparison.OrdinalIgnoreCase);
        var includeStatechart = string.IsNullOrWhiteSpace(section)
            || string.Equals(section, "statechart", StringComparison.OrdinalIgnoreCase);

        return new DiscoveryCapabilitiesResponse
        {
            ExpressionLanguages = includeLanguages
                ? new ExpressionLanguagesResponse
                {
                    Default = c.ExpressionLanguages.Default,
                    Supported = c.ExpressionLanguages.Supported.ToArray(),
                }
                : null,
            Statechart = includeStatechart
                ? new StatechartConventionsResponse
                {
                    GuardLanguage = c.Statechart.GuardLanguage,
                    ReservedEventPrefix = c.Statechart.ReservedEventPrefix,
                    SystemEvents = c.Statechart.SystemEvents
                        .Select(e => new SystemEventResponse { Event = e.Event, Description = e.Description })
                        .ToArray(),
                }
                : null,
        };
    }
}
