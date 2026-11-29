using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Loading;

/// <summary>
/// The runtime unmatched-outcome fail-fast mechanism: the synthetic
/// terminal step body <see cref="ShokuninDefinitionLoader"/> targets with a catch-all
/// <c>ExpressionOutcome&lt;object&gt;</c> ("not any of the step's explicit outcomes keys") whenever a
/// branching step declares NO <c>default</c>. Native workflow-core's own no-match behavior for an
/// unmatched <c>OutcomeValue</c> is to build NO next <c>ExecutionPointer</c> at all -- the step just
/// ends and the workflow instance sits there with nothing left to run: a SILENT STALL, never an
/// error, never a status change (the exact 2am-page failure this engine exists to prevent). Routing
/// an unmatched value here instead means it always lands on an
/// outcome, and that outcome's step always THROWS -- which, combined with this step's
/// <see cref="WorkflowStep.ErrorBehavior"/> being forced to <see cref="WorkflowErrorHandling.Terminate"/>
/// by the loader (never left at workflow-core's own default, which is uncapped <c>Retry</c> --
/// ADR-0008's trap), reliably ends the INSTANCE in <see cref="WorkflowStatus.Terminated"/> rather than
/// either stalling silently or retrying forever.
/// </summary>
/// <remarks>
/// <para>
/// Deliberately PUBLIC with a parameterless constructor and no constructor dependencies at all (not
/// even <c>IBinderRegistry</c>). A parameterless constructor means this step needs NO DI
/// registration in any host's <c>ServiceCollection</c>. For its diagnostic message it performs a
/// best-effort re-selection via <see cref="JsonPathBinder"/> against <c>ctx.Workflow.Data</c>,
/// catching any parse error for non-JSONPath <c>outcomeFrom</c> expressions and falling back to an
/// unresolved placeholder.
/// </para>
/// </remarks>
public sealed class UnmatchedOutcomeGuardStep : StepBodyAsync
{
    private static readonly JsonPathBinder BestEffortJsonPathBinder = new();
    private static readonly JmesPathBinder BestEffortJmesPathBinder = new();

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
        if (ctx.Workflow.Data is JsonObject data && !string.IsNullOrEmpty(OutcomeFromExpression))
        {
            try
            {
                var trimmed = OutcomeFromExpression.TrimStart();
                IPathBinder binder = trimmed.StartsWith('$')
                    ? BestEffortJsonPathBinder
                    : BestEffortJmesPathBinder;
                var selection = binder.Select(data, OutcomeFromExpression);
                unmatchedValueDescription = !selection.Found || selection.Value is null
                    ? "null"
                    : selection.Value is JsonValue val && val.GetValueKind() == JsonValueKind.String
                        ? val.GetValue<string>()
                        : selection.Value.ToJsonString();
            }
            catch
            {
                // Best-effort only -- leave the fallback description if neither binder can evaluate
                // the outcomeFrom expression.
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
