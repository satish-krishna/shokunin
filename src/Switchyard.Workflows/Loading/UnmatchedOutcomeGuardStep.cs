using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// Part B's runtime unmatched-outcome fail-fast mechanism (spec §7, task-9b-brief.md): the synthetic
/// terminal step body <see cref="SwitchyardDefinitionLoader"/> targets with a catch-all
/// <c>ExpressionOutcome&lt;object&gt;</c> ("not any of the step's explicit outcomes keys") whenever a
/// branching step declares NO <c>default</c>. Native workflow-core's own no-match behavior for an
/// unmatched <c>OutcomeValue</c> is to build NO next <c>ExecutionPointer</c> at all -- the step just
/// ends and the workflow instance sits there with nothing left to run: a SILENT STALL, never an
/// error, never a status change (the exact 2am-page failure this engine exists to prevent -- see the
/// task-9b brief and report). Routing an unmatched value here instead means it always lands on an
/// outcome, and that outcome's step always THROWS -- which, combined with this step's
/// <see cref="WorkflowStep.ErrorBehavior"/> being forced to <see cref="WorkflowErrorHandling.Terminate"/>
/// by the loader (never left at workflow-core's own default, which is uncapped <c>Retry</c> --
/// ADR-0008's trap), reliably ends the INSTANCE in <see cref="WorkflowStatus.Terminated"/> rather than
/// either stalling silently or retrying forever.
/// </summary>
/// <remarks>
/// <para>
/// Deliberately PUBLIC with a parameterless constructor and no constructor dependencies at all (not
/// even <c>IBinderRegistry</c>) -- decompiling <c>WorkflowStep.ConstructBody(IServiceProvider)</c>
/// (see <c>SchemaStep</c>'s remarks) shows it calls <c>serviceProvider.GetService(BodyType)</c> first
/// and falls back to a public-parameterless-constructor <c>Activator.CreateInstance</c> only when
/// that returns null. A parameterless constructor means this step needs NO DI registration in any
/// host's <c>ServiceCollection</c> -- unlike every other step body in this codebase, which the host
/// app must register by hand, a synthetic implementation-detail type the app never named in its own
/// JSON has no natural registration point for the app to remember. Because of that, this step does
/// NOT use the pluggable <c>IBinderRegistry</c>/<c>IPathBinder</c> abstraction to re-resolve
/// <see cref="OutcomeFromExpression"/>'s value for its diagnostic message -- instead it makes a
/// BEST-EFFORT re-selection via Newtonsoft's own <c>JToken.SelectToken</c> (the exact mechanism
/// <c>JsonPathBinder</c> itself wraps, stateless, no config needed) directly against
/// <c>ctx.Workflow.Data</c>. This is accurate for the common/default JSONPath case (matching the
/// canonical <c>outcomeFrom</c> examples throughout this codebase) and degrades gracefully -- catching
/// any exception and falling back to an "unresolved" placeholder in the message -- for a workflow
/// declaring a non-JSONPath <c>inputLanguage</c> (e.g. JMESPath) whose expression syntax
/// <c>SelectToken</c> cannot parse. Either way, the step name and the raw expression are always in the
/// message, so the diagnostic always names WHERE to look even when it can't show the exact value.
/// </para>
/// </remarks>
public sealed class UnmatchedOutcomeGuardStep : StepBodyAsync
{
    /// <summary>The workflow's id, wired as a constant Input by the loader -- for the diagnostic message.</summary>
    public string? WorkflowId { get; set; }

    /// <summary>The originating branching step's JSON id, wired as a constant Input by the loader.</summary>
    public string? OriginStepId { get; set; }

    /// <summary>
    /// The originating step's raw <c>outcomeFrom</c> expression, wired as a constant Input by the
    /// loader -- used both in the diagnostic message and for the best-effort re-selection described
    /// in this class's remarks.
    /// </summary>
    public string? OutcomeFromExpression { get; set; }

    public override Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        var unmatchedValueDescription = "(could not be re-resolved for this diagnostic)";
        if (ctx.Workflow.Data is JObject data && !string.IsNullOrEmpty(OutcomeFromExpression))
        {
            try
            {
                var token = data.SelectToken(OutcomeFromExpression);
                unmatchedValueDescription = token is null ? "null" : token.ToString();
            }
            catch
            {
                // Best-effort only (see this class's remarks) -- leave the fallback description for
                // a non-JSONPath outcomeFrom expression SelectToken cannot parse.
            }
        }

        throw new InvalidOperationException(
            $"Workflow '{WorkflowId}': step '{OriginStepId}' outcomeFrom '{OutcomeFromExpression}' " +
            $"produced the value {unmatchedValueDescription}, which matched none of the step's " +
            "declared 'outcomes' and no 'default' fallback was configured. Add a 'default', or make " +
            "the routing exhaustive, to avoid this fail-fast (spec §7: an unmatched outcome must " +
            "never leave the workflow instance silently stalled).");
    }
}
