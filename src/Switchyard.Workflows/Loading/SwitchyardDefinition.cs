using System.Collections.Generic;
using Newtonsoft.Json;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// The parsed v1 JSON workflow envelope (spec §4.1) -- a plain POCO, Newtonsoft-deserialized.
/// LEAF STEPS ONLY (Task 6 scope): no <c>outcomes</c>/<c>outcomeFrom</c>/<c>default</c> (branching,
/// Task 7) and no <c>onError</c> (Task 8) fields here by design -- adding them now, unwired, would
/// misrepresent this task's actual surface.
/// </summary>
public class SwitchyardDefinition
{
    /// <summary>Workflow definition id (spec §4.1).</summary>
    [JsonProperty("id", Required = Required.Always)]
    public string Id { get; set; } = default!;

    /// <summary>Definition version (spec §4.1).</summary>
    [JsonProperty("version", Required = Required.Always)]
    public int Version { get; set; }

    /// <summary>
    /// The expression language for this workflow's input-side read expressions
    /// (<see cref="StepDefinition.InputPath"/>). Workflow-level only; no per-step override (spec
    /// §4.1). Null/omitted resolves to the binder registry's default (JSONPath).
    /// </summary>
    [JsonProperty("inputLanguage")]
    public string? InputLanguage { get; set; }

    /// <summary>The workflow's steps, in definition order (spec §4.1). The first step is the entry point.</summary>
    [JsonProperty("steps", Required = Required.Always)]
    public List<StepDefinition> Steps { get; set; } = new();
}

/// <summary>
/// The parsed v1 JSON step (spec §4.2) -- leaf shape only (Task 6 scope). See
/// <see cref="SwitchyardDefinition"/>'s remarks for why <c>outcomes</c>/<c>outcomeFrom</c>/
/// <c>default</c>/<c>onError</c> are intentionally absent here.
/// </summary>
public class StepDefinition
{
    /// <summary>Unique-in-workflow string step id, used for wiring targets (spec §4.2).</summary>
    [JsonProperty("id", Required = Required.Always)]
    public string Id { get; set; } = default!;

    /// <summary>
    /// A logical name resolved via <see cref="IStepTypeRegistry"/> to a concrete
    /// <c>Switchyard.Workflows.Steps.SchemaStep</c> subclass -- not an assembly-qualified type name
    /// (spec §4.2).
    /// </summary>
    [JsonProperty("stepType", Required = Required.Always)]
    public string StepType { get; set; } = default!;

    /// <summary>
    /// Expression selecting this step's input slice from the workflow data, in the workflow's
    /// <see cref="SwitchyardDefinition.InputLanguage"/>. Omitted -> whole-document bind (spec §4.2).
    /// </summary>
    [JsonProperty("inputPath")]
    public string? InputPath { get; set; }

    /// <summary>
    /// JSONPath location where the step's output DTO is written -- always JSONPath, independent of
    /// <see cref="SwitchyardDefinition.InputLanguage"/> (spec §4.2). Omitted -> merge at root.
    /// </summary>
    [JsonProperty("outputPath")]
    public string? OutputPath { get; set; }

    /// <summary>
    /// Unconditional next step id (spec §4.2). LEAF ROUTING ONLY: this task does not wire
    /// <c>outcomes</c>/<c>outcomeFrom</c>/<c>default</c> (Task 7). Omitted -> this step ends the
    /// workflow.
    /// </summary>
    [JsonProperty("next")]
    public string? Next { get; set; }
}
