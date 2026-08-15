using System.Collections.Generic;
using Newtonsoft.Json;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// The parsed v1 JSON workflow envelope (spec §4.1) -- a plain POCO, Newtonsoft-deserialized. Steps
/// support leaf routing (Task 6, <see cref="StepDefinition.Next"/>), branching (Task 7,
/// <see cref="StepDefinition.Outcomes"/>/<see cref="StepDefinition.OutcomeFrom"/>/
/// <see cref="StepDefinition.Default"/>), and error handling (Task 8, <see cref="StepDefinition.OnError"/>).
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
/// The parsed v1 JSON step (spec §4.2). Task 6 shipped leaf routing (<see cref="Next"/>) only; Task 7
/// added branching (<see cref="Outcomes"/>/<see cref="OutcomeFrom"/>/<see cref="Default"/>); Task 8
/// adds step-level error handling (<see cref="OnError"/>). See <see cref="SwitchyardDefinitionLoader"/>'s
/// remarks for why a step is EITHER a leaf (<see cref="Next"/> only) OR a branch point
/// (<see cref="Outcomes"/>/<see cref="OutcomeFrom"/>/<see cref="Default"/> only) -- never both on the
/// same step. <see cref="OnError"/> is orthogonal to routing and may accompany either shape.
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
    /// Unconditional next step id (spec §4.2). LEAF ROUTING ONLY -- a step declaring <see cref="Next"/>
    /// must not also declare <see cref="Outcomes"/> (see <see cref="SwitchyardDefinitionLoader"/>'s
    /// remarks). Omitted -> this step ends the workflow (unless it is a branch point instead).
    /// </summary>
    [JsonProperty("next")]
    public string? Next { get; set; }

    /// <summary>
    /// Branch routing map: matched value (as it appears after <see cref="OutcomeFrom"/> selects it) ->
    /// target step id (spec §4.2/§9.1). Presence of a non-empty <see cref="Outcomes"/> makes this step
    /// a BRANCH POINT: the loader wires <see cref="OutcomeFrom"/> onto the step body and builds one
    /// value-matching outcome per entry instead of a <see cref="Next"/>-style linear outcome. Null/
    /// omitted -> this is a leaf step (see <see cref="Next"/>).
    /// </summary>
    [JsonProperty("outcomes")]
    public Dictionary<string, string>? Outcomes { get; set; }

    /// <summary>
    /// Read expression (in the workflow's <c>inputLanguage</c>), evaluated over this step's
    /// POST-output data, whose selected value is matched against <see cref="Outcomes"/>' keys (spec
    /// §9.1). Only meaningful when <see cref="Outcomes"/> is set; wired onto the step body as a
    /// constant Input identically to <c>inputPath</c>/<c>outputPath</c> (Task 6's mechanism).
    /// </summary>
    [JsonProperty("outcomeFrom")]
    public string? OutcomeFrom { get; set; }

    /// <summary>
    /// Fallback target step id when the <see cref="OutcomeFrom"/> value matches none of
    /// <see cref="Outcomes"/>' keys (spec §9.1). Optional even on a branch step in THIS task -- an
    /// unmatched value with no <see cref="Default"/> is Task 9's load-time-validation/fail-fast
    /// concern, not Task 7's.
    /// </summary>
    [JsonProperty("default")]
    public string? Default { get; set; }

    /// <summary>
    /// Step-level error-handling policy (spec §4.2/§9.4/§9.5, ADR-0008). Null/omitted -> workflow-
    /// core's own defaults apply (unmodified <see cref="WorkflowCore.Models.WorkflowStep.ErrorBehavior"/>
    /// etc. all stay null, i.e. workflow-core's own <c>DefaultErrorBehavior</c> governs). See
    /// <see cref="OnErrorDefinition"/> for the field-by-field mapping to native
    /// <see cref="WorkflowCore.Models.WorkflowStep"/> properties, and this task's report for why
    /// <see cref="OnErrorDefinition.MaxRetries"/>/<see cref="OnErrorDefinition.OnExhausted"/> are
    /// parsed here but NOT yet enforced by <see cref="SwitchyardDefinitionLoader"/> (native
    /// Workflow-Core <c>Retry</c> is uncapped; capping needs a seam outside the loader -- pending a
    /// ruling, see the task-8 report).
    /// </summary>
    [JsonProperty("onError")]
    public OnErrorDefinition? OnError { get; set; }
}

/// <summary>
/// The parsed v1 JSON <c>onError</c> object (spec §4.2). <see cref="Behavior"/>/
/// <see cref="RetryInterval"/>/<see cref="CompensateWith"/> map directly onto native
/// <see cref="WorkflowCore.Models.WorkflowStep"/> properties (<c>ErrorBehavior</c>/<c>RetryInterval</c>/
/// <c>CompensationStepId</c>) -- <see cref="SwitchyardDefinitionLoader"/>'s straightforward Part 1
/// mapping. <see cref="MaxRetries"/>/<see cref="OnExhausted"/> have NO native Workflow-Core
/// equivalent (ADR-0008: native <c>Retry</c> retries forever) and are Part 2 -- currently parsed but
/// NOT enforced (see this task's report).
/// </summary>
public class OnErrorDefinition
{
    /// <summary>
    /// One of <c>retry</c>/<c>suspend</c>/<c>compensate</c>/<c>terminate</c> (spec §4.2), matched
    /// case-insensitively against <see cref="WorkflowCore.Models.WorkflowErrorHandling"/>'s member
    /// names. Required when <see cref="StepDefinition.OnError"/> is present.
    /// </summary>
    [JsonProperty("behavior", Required = Required.Always)]
    public string Behavior { get; set; } = default!;

    /// <summary>
    /// TimeSpan string (e.g. <c>"00:00:30"</c>), for <c>behavior: retry</c> -- maps to
    /// <see cref="WorkflowCore.Models.WorkflowStep.RetryInterval"/>. Optional; workflow-core falls
    /// back to <c>WorkflowDefinition.DefaultErrorRetryInterval</c>/<c>WorkflowOptions.ErrorRetryInterval</c>
    /// when null (decompiled: <c>RetryHandler.Handle</c>).
    /// </summary>
    [JsonProperty("retryInterval")]
    public TimeSpan? RetryInterval { get; set; }

    /// <summary>
    /// Engine-enforced retry cap (spec §4.2, ADR-0008) -- NOT a native Workflow-Core concept. Parsed
    /// here but not yet wired to any enforcement (see this task's report for the pending seam
    /// ruling).
    /// </summary>
    [JsonProperty("maxRetries")]
    public int? MaxRetries { get; set; }

    /// <summary>
    /// Target stepId for <c>behavior: compensate</c> -- resolved to
    /// <see cref="WorkflowCore.Models.WorkflowStep.CompensationStepId"/> (an int) via the same
    /// string-id -&gt; int-id map <see cref="SwitchyardDefinitionLoader"/> uses for <c>next</c>/
    /// <c>outcomes</c> targets.
    /// </summary>
    [JsonProperty("compensateWith")]
    public string? CompensateWith { get; set; }

    /// <summary>
    /// One of <c>suspend</c>/<c>terminate</c>/<c>compensate</c> (spec §4.2), applied when
    /// <see cref="MaxRetries"/> is reached. Default (null/omitted) is <c>suspend</c>. Parsed but not
    /// yet enforced (see this task's report).
    /// </summary>
    [JsonProperty("onExhausted")]
    public string? OnExhausted { get; set; }
}
