using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace Shokunin.Workflows.Metadata;

/// <summary>
/// Structured descriptor for one built-in workflow step shape (such as <c>foreach</c>, <c>if</c>,
/// <c>delay</c>, or <c>waitFor</c>) supported natively by <see cref="Loading.ShokuninDefinitionLoader"/>.
/// </summary>
public sealed record BuiltInStepShapeDescriptor(
    string ShapeKey,
    string DisplayName,
    string Description,
    string Category,
    IReadOnlyList<string> Tags,
    string Version,
    string? Icon,
    bool IsContainer,
    bool AllowsBodyWriteBack,
    bool SupportsNext,
    bool SupportsOutcomes,
    bool SupportsOutputPath,
    bool SupportsOnError,
    JsonObject ConfigSchema);

/// <summary>
/// Read-only catalog of all built-in workflow step shapes supported by Shokunin's definition loader.
/// </summary>
public interface IBuiltInStepShapeCatalog
{
    IReadOnlyList<BuiltInStepShapeDescriptor> GetAll();

    bool TryGet(string shapeKey, out BuiltInStepShapeDescriptor? descriptor);

    bool IsReservedShapeKey(string logicalName);
}

/// <summary>
/// Default immutable <see cref="IBuiltInStepShapeCatalog"/> enumerating the 9 built-in workflow shapes
/// (control flow, timers, and external event primitives).
/// </summary>
public sealed class BuiltInStepShapeCatalog : IBuiltInStepShapeCatalog
{
    public static BuiltInStepShapeCatalog Default { get; } = new();

    private readonly IReadOnlyList<BuiltInStepShapeDescriptor> _all;
    private readonly Dictionary<string, BuiltInStepShapeDescriptor> _byKey;

    public BuiltInStepShapeCatalog()
    {
        _all =
        [
            new BuiltInStepShapeDescriptor(
                ShapeKey: "foreach",
                DisplayName: "For Each",
                Description: "Iterates over an array of objects selected from workflow data and runs a side-effect-only body per item.",
                Category: "Control Flow",
                Tags: ["control-flow", "loop", "container"],
                Version: "1.0.0",
                Icon: "repeat",
                IsContainer: true,
                AllowsBodyWriteBack: false,
                SupportsNext: true,
                SupportsOutcomes: false,
                SupportsOutputPath: false,
                SupportsOnError: false,
                ConfigSchema: ParseSchema("""
                    {
                      "type": "object",
                      "properties": {
                        "foreach": { "type": "string", "description": "Expression in the workflow inputLanguage selecting an array of objects to iterate." },
                        "runParallel": { "type": "boolean", "default": false, "description": "When true, iterates items concurrently." },
                        "do": { "type": "array", "minItems": 1, "description": "Ordered list of side-effect-only body steps bound to each item." }
                      },
                      "required": ["foreach", "do"]
                    }
                    """)),

            new BuiltInStepShapeDescriptor(
                ShapeKey: "if",
                DisplayName: "If",
                Description: "Evaluates a boolean predicate expression against workflow data and executes the nested body when true.",
                Category: "Control Flow",
                Tags: ["control-flow", "conditional", "container"],
                Version: "1.0.0",
                Icon: "git-branch",
                IsContainer: true,
                AllowsBodyWriteBack: true,
                SupportsNext: true,
                SupportsOutcomes: false,
                SupportsOutputPath: false,
                SupportsOnError: false,
                ConfigSchema: ParseSchema("""
                    {
                      "type": "object",
                      "properties": {
                        "if": { "type": "string", "description": "Boolean predicate expression in the workflow inputLanguage." },
                        "do": { "type": "array", "minItems": 1, "description": "Ordered list of leaf body steps executed when the predicate evaluates to true." }
                      },
                      "required": ["if", "do"]
                    }
                    """)),

            new BuiltInStepShapeDescriptor(
                ShapeKey: "while",
                DisplayName: "While",
                Description: "Repeatedly executes the nested body while a boolean predicate expression against workflow data evaluates to true.",
                Category: "Control Flow",
                Tags: ["control-flow", "loop", "container"],
                Version: "1.0.0",
                Icon: "refresh-cw",
                IsContainer: true,
                AllowsBodyWriteBack: true,
                SupportsNext: true,
                SupportsOutcomes: false,
                SupportsOutputPath: false,
                SupportsOnError: false,
                ConfigSchema: ParseSchema("""
                    {
                      "type": "object",
                      "properties": {
                        "while": { "type": "string", "description": "Boolean predicate expression in the workflow inputLanguage re-evaluated before each iteration." },
                        "do": { "type": "array", "minItems": 1, "description": "Ordered list of leaf body steps executed on each iteration." }
                      },
                      "required": ["while", "do"]
                    }
                    """)),

            new BuiltInStepShapeDescriptor(
                ShapeKey: "parallel",
                DisplayName: "Parallel",
                Description: "Executes multiple side-effect-only step branches concurrently and joins when all branches complete.",
                Category: "Control Flow",
                Tags: ["control-flow", "concurrency", "container"],
                Version: "1.0.0",
                Icon: "columns",
                IsContainer: true,
                AllowsBodyWriteBack: false,
                SupportsNext: true,
                SupportsOutcomes: false,
                SupportsOutputPath: false,
                SupportsOnError: false,
                ConfigSchema: ParseSchema("""
                    {
                      "type": "object",
                      "properties": {
                        "branches": {
                          "type": "array",
                          "minItems": 1,
                          "items": { "type": "array", "minItems": 1 },
                          "description": "Concurrent branches, each an ordered list of side-effect-only leaf steps."
                        }
                      },
                      "required": ["branches"]
                    }
                    """)),

            new BuiltInStepShapeDescriptor(
                ShapeKey: "delay",
                DisplayName: "Delay",
                Description: "Pauses workflow execution for a literal TimeSpan or a duration resolved from workflow data.",
                Category: "Timers",
                Tags: ["timer", "delay"],
                Version: "1.0.0",
                Icon: "clock",
                IsContainer: false,
                AllowsBodyWriteBack: false,
                SupportsNext: true,
                SupportsOutcomes: false,
                SupportsOutputPath: false,
                SupportsOnError: false,
                ConfigSchema: ParseSchema("""
                    {
                      "type": "object",
                      "properties": {
                        "delay": { "type": "string", "description": "Literal TimeSpan (e.g. 00:05:00) or path expression resolving to a non-negative duration." }
                      },
                      "required": ["delay"]
                    }
                    """)),

            new BuiltInStepShapeDescriptor(
                ShapeKey: "recur",
                DisplayName: "Recur",
                Description: "Runs a side-effect-only body on a recurring interval until a boolean stop predicate becomes true.",
                Category: "Timers",
                Tags: ["timer", "loop", "container"],
                Version: "1.0.0",
                Icon: "repeat",
                IsContainer: true,
                AllowsBodyWriteBack: false,
                SupportsNext: true,
                SupportsOutcomes: false,
                SupportsOutputPath: false,
                SupportsOnError: false,
                ConfigSchema: ParseSchema("""
                    {
                      "type": "object",
                      "properties": {
                        "recur": {
                          "type": "object",
                          "properties": {
                            "every": { "type": "string", "description": "Literal TimeSpan or path expression for the recurrence interval." },
                            "until": { "type": "string", "description": "Boolean predicate expression in the workflow inputLanguage; stops when true." }
                          },
                          "required": ["every", "until"]
                        },
                        "do": { "type": "array", "minItems": 1, "description": "Side-effect-only body steps run on each tick." }
                      },
                      "required": ["recur", "do"]
                    }
                    """)),

            new BuiltInStepShapeDescriptor(
                ShapeKey: "schedule",
                DisplayName: "Schedule",
                Description: "Schedules a detached side-effect-only body to run after a delay while the main flow continues immediately.",
                Category: "Timers",
                Tags: ["timer", "async", "container"],
                Version: "1.0.0",
                Icon: "calendar-clock",
                IsContainer: true,
                AllowsBodyWriteBack: false,
                SupportsNext: true,
                SupportsOutcomes: false,
                SupportsOutputPath: false,
                SupportsOnError: false,
                ConfigSchema: ParseSchema("""
                    {
                      "type": "object",
                      "properties": {
                        "schedule": { "type": "string", "description": "Literal TimeSpan or path expression for the deferred execution delay." },
                        "do": { "type": "array", "minItems": 1, "description": "Detached side-effect-only body steps executed after the delay." }
                      },
                      "required": ["schedule", "do"]
                    }
                    """)),

            new BuiltInStepShapeDescriptor(
                ShapeKey: "waitFor",
                DisplayName: "Wait For Event",
                Description: "Parks workflow execution until a named external event matching the correlation key arrives, writing its payload to workflow data.",
                Category: "Events",
                Tags: ["events", "async"],
                Version: "1.0.0",
                Icon: "bell",
                IsContainer: false,
                AllowsBodyWriteBack: false,
                SupportsNext: true,
                SupportsOutcomes: false,
                SupportsOutputPath: true,
                SupportsOnError: false,
                ConfigSchema: ParseSchema("""
                    {
                      "type": "object",
                      "properties": {
                        "waitFor": {
                          "type": "object",
                          "properties": {
                            "event": { "type": "string", "description": "Literal external event name to wait on." },
                            "key": { "type": "string", "description": "Correlation key: a JSONPath starting with '$' or a literal string." }
                          },
                          "required": ["event", "key"]
                        },
                        "outputPath": { "type": "string", "description": "Optional simple JSONPath location where the event payload is written." }
                      },
                      "required": ["waitFor"]
                    }
                    """)),

            new BuiltInStepShapeDescriptor(
                ShapeKey: "publishEvent",
                DisplayName: "Publish Event",
                Description: "Emits a named external event with a correlation key and optional payload slice selected from workflow data.",
                Category: "Events",
                Tags: ["events", "async"],
                Version: "1.0.0",
                Icon: "send",
                IsContainer: false,
                AllowsBodyWriteBack: false,
                SupportsNext: true,
                SupportsOutcomes: false,
                SupportsOutputPath: false,
                SupportsOnError: false,
                ConfigSchema: ParseSchema("""
                    {
                      "type": "object",
                      "properties": {
                        "publishEvent": {
                          "type": "object",
                          "properties": {
                            "event": { "type": "string", "description": "Literal external event name to emit." },
                            "key": { "type": "string", "description": "Correlation key: a JSONPath starting with '$' or a literal string." },
                            "payload": { "type": "string", "description": "Optional JSONPath selecting the event payload from workflow data." }
                          },
                          "required": ["event", "key"]
                        }
                      },
                      "required": ["publishEvent"]
                    }
                    """)),
        ];

        _byKey = new Dictionary<string, BuiltInStepShapeDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in _all)
        {
            _byKey[descriptor.ShapeKey] = descriptor;
        }
    }

    public IReadOnlyList<BuiltInStepShapeDescriptor> GetAll() => _all;

    public bool TryGet(string shapeKey, out BuiltInStepShapeDescriptor? descriptor)
    {
        if (string.IsNullOrWhiteSpace(shapeKey))
        {
            descriptor = null;
            return false;
        }

        return _byKey.TryGetValue(shapeKey, out descriptor);
    }

    public bool IsReservedShapeKey(string logicalName) =>
        !string.IsNullOrWhiteSpace(logicalName) && _byKey.ContainsKey(logicalName);

    private static JsonObject ParseSchema(string json) =>
        (JsonObject)JsonNode.Parse(json)!;
}
