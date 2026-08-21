using System.Collections.Generic;
using Newtonsoft.Json;

namespace Shokunin.Workflows.Loading;

/// <summary>
/// The parsed v1 JSON workflow envelope -- a plain POCO, Newtonsoft-deserialized. Steps
/// support leaf routing (<see cref="StepDefinition.Next"/>), branching
/// (<see cref="StepDefinition.Outcomes"/>/<see cref="StepDefinition.OutcomeFrom"/>/
/// <see cref="StepDefinition.Default"/>), and error handling (<see cref="StepDefinition.OnError"/>).
/// </summary>
public class ShokuninDefinition
{
    /// <summary>Workflow definition id.</summary>
    [JsonProperty("id", Required = Required.Always)]
    public string Id { get; set; } = default!;

    /// <summary>Definition version.</summary>
    [JsonProperty("version", Required = Required.Always)]
    public int Version { get; set; }

    /// <summary>
    /// The expression language for this workflow's input-side read expressions
    /// (<see cref="StepDefinition.InputPath"/>). Workflow-level only; no per-step override.
    /// Null/omitted resolves to the binder registry's default (JSONPath).
    /// </summary>
    [JsonProperty("inputLanguage")]
    public string? InputLanguage { get; set; }

    /// <summary>The workflow's steps, in definition order. The first step is the entry point.</summary>
    [JsonProperty("steps", Required = Required.Always)]
    public List<StepDefinition> Steps { get; set; } = new();
}

/// <summary>
/// The parsed v1 JSON step. Steps support leaf routing (<see cref="Next"/>), branching
/// (<see cref="Outcomes"/>/<see cref="OutcomeFrom"/>/<see cref="Default"/>), and step-level error
/// handling (<see cref="OnError"/>). See <see cref="ShokuninDefinitionLoader"/>'s
/// remarks for why a step is EITHER a leaf (<see cref="Next"/> only) OR a branch point
/// (<see cref="Outcomes"/>/<see cref="OutcomeFrom"/>/<see cref="Default"/> only) -- never both on the
/// same step. <see cref="OnError"/> is orthogonal to routing and may accompany either shape.
/// </summary>
public class StepDefinition
{
    /// <summary>Unique-in-workflow string step id, used for wiring targets.</summary>
    [JsonProperty("id", Required = Required.Always)]
    public string Id { get; set; } = default!;

    /// <summary>
    /// A logical name resolved via <see cref="IStepTypeRegistry"/> to a concrete
    /// <c>Shokunin.Workflows.Steps.SchemaStep</c> subclass -- not an assembly-qualified type name.
    /// </summary>
    [JsonProperty("stepType", Required = Required.Always)]
    public string StepType { get; set; } = default!;

    /// <summary>
    /// Expression selecting this step's input slice from the workflow data, in the workflow's
    /// <see cref="ShokuninDefinition.InputLanguage"/>. Omitted -> whole-document bind.
    /// </summary>
    [JsonProperty("inputPath")]
    public string? InputPath { get; set; }

    /// <summary>
    /// JSONPath location where the step's output DTO is written -- always JSONPath, independent of
    /// <see cref="ShokuninDefinition.InputLanguage"/>. Omitted -> merge at root.
    /// </summary>
    [JsonProperty("outputPath")]
    public string? OutputPath { get; set; }

    /// <summary>
    /// Unconditional next step id. LEAF ROUTING ONLY -- a step declaring <see cref="Next"/>
    /// must not also declare <see cref="Outcomes"/> (see <see cref="ShokuninDefinitionLoader"/>'s
    /// remarks). Omitted -> this step ends the workflow (unless it is a branch point instead).
    /// </summary>
    [JsonProperty("next")]
    public string? Next { get; set; }

    /// <summary>
    /// Branch routing map: matched value (as it appears after <see cref="OutcomeFrom"/> selects it) ->
    /// target step id. Presence of a non-empty <see cref="Outcomes"/> makes this step
    /// a BRANCH POINT: the loader wires <see cref="OutcomeFrom"/> onto the step body and builds one
    /// value-matching outcome per entry instead of a <see cref="Next"/>-style linear outcome. Null/
    /// omitted -> this is a leaf step (see <see cref="Next"/>).
    /// </summary>
    [JsonProperty("outcomes")]
    public Dictionary<string, string>? Outcomes { get; set; }

    /// <summary>
    /// Read expression (in the workflow's <c>inputLanguage</c>), evaluated over this step's
    /// POST-output data, whose selected value is matched against <see cref="Outcomes"/>' keys.
    /// Only meaningful when <see cref="Outcomes"/> is set; wired onto the step body as a
    /// constant Input identically to <c>inputPath</c>/<c>outputPath</c>.
    /// </summary>
    [JsonProperty("outcomeFrom")]
    public string? OutcomeFrom { get; set; }

    /// <summary>
    /// Fallback target step id when the <see cref="OutcomeFrom"/> value matches none of
    /// <see cref="Outcomes"/>' keys. Optional even on a branch step -- an
    /// unmatched value with no <see cref="Default"/> is a load-time-validation/fail-fast
    /// concern, handled separately.
    /// </summary>
    [JsonProperty("default")]
    public string? Default { get; set; }

    /// <summary>
    /// Step-level error-handling policy (ADR-0008). Null/omitted -> workflow-
    /// core's own defaults apply (unmodified <see cref="WorkflowCore.Models.WorkflowStep.ErrorBehavior"/>
    /// etc. all stay null, i.e. workflow-core's own <c>DefaultErrorBehavior</c> governs). See
    /// <see cref="OnErrorDefinition"/> for the field-by-field mapping to native
    /// <see cref="WorkflowCore.Models.WorkflowStep"/> properties.
    /// <see cref="OnErrorDefinition.MaxRetries"/>/<see cref="OnErrorDefinition.OnExhausted"/> are
    /// parsed here but NOT yet enforced by <see cref="ShokuninDefinitionLoader"/> (native
    /// Workflow-Core <c>Retry</c> is uncapped; capping needs a seam outside the loader).
    /// </summary>
    [JsonProperty("onError")]
    public OnErrorDefinition? OnError { get; set; }

    /// <summary>
    /// FOREACH SHAPE. The collection expression (in the workflow's inputLanguage) selecting the array
    /// to iterate, evaluated against the parent document. Presence makes this a foreach container step;
    /// it must carry <see cref="Do"/> and must NOT carry <see cref="Outcomes"/>/<see cref="OutcomeFrom"/>.
    /// </summary>
    [JsonProperty("foreach")]
    public string? Foreach { get; set; }

    /// <summary>
    /// FOREACH SHAPE. The loop body: an ordered, non-empty list of leaf-only, side-effect-only body
    /// steps. Each binds the current item as its typed input (BindsFromItem) and must not declare
    /// outcomes/outcomeFrom/outputPath or its own foreach (v1: leaf-only bodies).
    /// </summary>
    [JsonProperty("do")]
    public List<StepDefinition>? Do { get; set; }

    /// <summary>
    /// FOREACH SHAPE. Iterate in parallel when true. Optional; defaults false (sequential).
    /// </summary>
    [JsonProperty("runParallel")]
    public bool RunParallel { get; set; }

    /// <summary>IF/WHILE SHAPE. The boolean predicate expression (in the workflow's inputLanguage),
    /// evaluated against the whole Data document. Presence makes this an `if`/`while` container step.</summary>
    [JsonProperty("if")]
    public string? If { get; set; }

    /// <summary>IF/WHILE SHAPE. See <see cref="If"/> — the `while` predicate, re-evaluated each iteration.</summary>
    [JsonProperty("while")]
    public string? While { get; set; }

    /// <summary>PARALLEL SHAPE. A list of branches, each a list of leaf steps, run concurrently.
    /// Presence makes this a `parallel` container step. Each branch's steps chain among themselves
    /// via `next`; branches are side-effect-only (no write-back to Data).</summary>
    [JsonProperty("branches")]
    public List<List<StepDefinition>>? Branches { get; set; }

    /// <summary>DELAY SHAPE. Pause interval as a literal TimeSpan (e.g. "00:05:00") OR a binder path
    /// (in the workflow's inputLanguage) resolving to one at runtime. Presence makes this a leaf
    /// `delay` step; it may carry <see cref="Next"/> but must not carry <see cref="Do"/> or
    /// <see cref="Outcomes"/>/<see cref="OutcomeFrom"/>.</summary>
    [JsonProperty("delay")]
    public string? Delay { get; set; }

    /// <summary>SCHEDULE SHAPE. Deferred-block interval (literal-or-path, like <see cref="Delay"/>).
    /// Presence makes this a `schedule` container: the <see cref="Do"/> block runs detached after the
    /// interval while the main flow continues past this step (fire-and-forget).</summary>
    [JsonProperty("schedule")]
    public string? Schedule { get; set; }

    /// <summary>RECUR SHAPE. Presence makes this a `recur` container: the <see cref="Do"/> block runs
    /// every <see cref="RecurDefinition.Every"/> until <see cref="RecurDefinition.Until"/> resolves
    /// true.</summary>
    [JsonProperty("recur")]
    public RecurDefinition? Recur { get; set; }

    /// <summary>WAITFOR SHAPE. Presence makes this a leaf `waitFor` step: it parks on the named
    /// external event keyed by <see cref="WaitForDefinition.Key"/> and, on resume, lands the event
    /// payload at <see cref="OutputPath"/>, then continues via <see cref="Next"/>. Not a branch point
    /// and not a container (`do`/`outcomes` rejected).</summary>
    [JsonProperty("waitFor")]
    public WaitForDefinition? WaitFor { get; set; }

    /// <summary>PUBLISHEVENT SHAPE. Presence makes this a leaf `publishEvent` step: it emits the
    /// named external event, keyed by <see cref="PublishEventDefinition.Key"/>, carrying the payload
    /// selected by <see cref="PublishEventDefinition.Payload"/> (if any), then continues via
    /// <see cref="Next"/>. Not a branch point and not a container (`do`/`outcomes` rejected).</summary>
    [JsonProperty("publishEvent")]
    public PublishEventDefinition? PublishEvent { get; set; }
}

/// <summary>
/// The parsed v1 JSON <c>onError</c> object. <see cref="Behavior"/>/
/// <see cref="RetryInterval"/>/<see cref="CompensateWith"/> map directly onto native
/// <see cref="WorkflowCore.Models.WorkflowStep"/> properties (<c>ErrorBehavior</c>/<c>RetryInterval</c>/
/// <c>CompensationStepId</c>) -- <see cref="ShokuninDefinitionLoader"/>'s straightforward
/// mapping. <see cref="MaxRetries"/>/<see cref="OnExhausted"/> have NO native Workflow-Core
/// equivalent (ADR-0008: native <c>Retry</c> retries forever); currently parsed but
/// NOT enforced.
/// </summary>
public class OnErrorDefinition
{
    /// <summary>
    /// One of <c>retry</c>/<c>suspend</c>/<c>compensate</c>/<c>terminate</c>, matched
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
    /// Engine-enforced retry cap (ADR-0008) -- NOT a native Workflow-Core concept. Parsed
    /// here but not yet wired to any enforcement.
    /// </summary>
    [JsonProperty("maxRetries")]
    public int? MaxRetries { get; set; }

    /// <summary>
    /// Target stepId for <c>behavior: compensate</c> -- resolved to
    /// <see cref="WorkflowCore.Models.WorkflowStep.CompensationStepId"/> (an int) via the same
    /// string-id -&gt; int-id map <see cref="ShokuninDefinitionLoader"/> uses for <c>next</c>/
    /// <c>outcomes</c> targets.
    /// </summary>
    [JsonProperty("compensateWith")]
    public string? CompensateWith { get; set; }

    /// <summary>
    /// One of <c>suspend</c>/<c>terminate</c>/<c>compensate</c>, applied when
    /// <see cref="MaxRetries"/> is reached. Default (null/omitted) is <c>suspend</c>. Parsed but not
    /// yet enforced.
    /// </summary>
    [JsonProperty("onExhausted")]
    public string? OnExhausted { get; set; }
}

/// <summary>The parsed v1 JSON <c>recur</c> object: an interval and a stop predicate.</summary>
public class RecurDefinition
{
    /// <summary>Iteration interval — a literal TimeSpan OR a binder path (workflow inputLanguage).</summary>
    [JsonProperty("every")]
    public string? Every { get; set; }

    /// <summary>Stop predicate: a binder path (workflow inputLanguage) that MUST resolve to a JSON
    /// boolean on every evaluation, INCLUDING the first (before the body runs once). Recur stops when
    /// it is true. Always a path — a stop condition is inherently a predicate.</summary>
    [JsonProperty("until")]
    public string? Until { get; set; }
}

/// <summary>The parsed v1 JSON <c>waitFor</c> object: the external event name and its correlation key.</summary>
public sealed class WaitForDefinition
{
    /// <summary>The external event name to wait on (literal).</summary>
    [JsonProperty("event", Required = Required.Always)]
    public string Event { get; set; } = default!;

    /// <summary>The event key: a JSONPath (starts with '$') read from Data at runtime, or a literal.</summary>
    [JsonProperty("key", Required = Required.Always)]
    public string Key { get; set; } = default!;
}

/// <summary>The parsed v1 JSON <c>publishEvent</c> object: the external event name, its correlation
/// key, and an optional payload selector.</summary>
public sealed class PublishEventDefinition
{
    /// <summary>The external event name to emit (literal).</summary>
    [JsonProperty("event", Required = Required.Always)]
    public string Event { get; set; } = default!;

    /// <summary>The event key: a JSONPath (starts with '$') read from Data at runtime, or a literal.</summary>
    [JsonProperty("key", Required = Required.Always)]
    public string Key { get; set; } = default!;

    /// <summary>JSONPath selecting the event payload out of this workflow's Data. Omitted -> an
    /// empty object payload.</summary>
    [JsonProperty("payload")]
    public string? Payload { get; set; }
}
