using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shokunin.Statecharts.Diagnostics;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// Task 8 (ADR-0022 carry-forward (d)): terminates a state's armed <see cref="EscalationTimerWorkflow"/>
/// + <see cref="EscalationBridgeWorkflow"/> pair by the same <c>reference</c> <see cref="EnterStateStep"/>
/// stamps on both when it arms them (<see cref="EscalationTimerWorkflow.CorrelationKey"/>). This is the
/// mechanism <c>TerminateByReferenceSpikeTests</c> proved out: workflow-core 3.14.0's public API has no
/// reference-indexed instance query, so this filters the (small, bounded by "currently armed deadlines
/// system-wide") Runnable set of each workflow TYPE server-side via the one instance-query method that
/// takes server-side filters at all (the <c>[Obsolete]</c> <c>GetWorkflowInstances(status, type, ...)</c>),
/// then matches <see cref="WorkflowInstance.Reference"/> client-side.
/// </summary>
/// <remarks>
/// The armed instance ids are deliberately NEVER stored on the entity row (a second <c>Save</c> in
/// <see cref="EnterStateStep"/> would double-advance <c>seq</c> and corrupt the epoch model) -- this
/// is why cancellation must rediscover the pair through the host/persistence layer instead of a direct
/// id lookup.
/// </remarks>
internal static class EscalationCancellation
{
    /// <summary>
    /// Fetch cap for the Runnable-instances-of-one-type query: comfortably above the number of
    /// deadlines any one system is expected to have concurrently armed at once. This is a benign-leak
    /// cleanup path, not a correctness-critical one, so a cap that is occasionally too low costs a
    /// rare cache-of-leaked-pairs, never a wrong cancellation. One addendum from review: there is no
    /// deterministic <c>ORDER BY</c> on <c>GetWorkflowInstances</c>, so on a busy system running
    /// literally &gt;= <see cref="FetchCap"/> concurrent deadlines, the page returned could
    /// nondeterministically omit a recently-armed pair -- that pair just degrades to the ORIGINAL
    /// benign leak (it stays parked until its own delay elapses), never a wrong cancellation of some
    /// other pair.
    /// </summary>
    private const int FetchCap = 200;

    /// <summary>Bounded retries against workflow-core's own per-instance lock (see remarks below).</summary>
    private const int MaxTerminateAttempts = 10;

    /// <summary>
    /// Terminates the Runnable timer and bridge instances carrying <paramref name="reference"/>, if
    /// any are still Runnable (both are typically still armed and parked, but this tolerates either
    /// already having fired/completed/been terminated -- e.g. a retry after a partial failure).
    /// </summary>
    /// <remarks>
    /// Review fix (IMPORTANT #1): this call happens AFTER <see cref="ApplyTransitionStep"/>'s single
    /// entity write has already committed, and <see cref="TransitionWorkflow"/> sets that step's
    /// <c>ErrorBehavior</c> to <c>Terminate</c> -- an unhandled exception here would end the WHOLE
    /// transition instance before <see cref="EnterStateStep"/> (the next step) ever runs, silently and
    /// permanently dropping the entity's activity launch and its new deadline's arming, even though the
    /// entity is durably in its new state. Closing a BENIGN leak must never risk that. Every exception
    /// from the query or the terminate calls below is therefore caught here, logged, and swallowed --
    /// a failed cancel degrades to the ORIGINAL leak (the pair just stays parked until its own delay
    /// elapses), never to a dropped state-entry.
    /// </remarks>
    public static async Task CancelArmedPair(IWorkflowHost host, string reference)
    {
        // A child span under the ambient dispatch span (cancel-on-exit runs inside ApplyTransitionStep,
        // itself inside the dispatch slice) wrapping the query + terminate I/O, so a slow/failed cancel
        // is visible in the trace (ADR: escalation cancel).
        using var cancelSpan = StatechartDiagnostics.Source.StartActivity(StatechartDiagnostics.Spans.EscalationCancel);
        cancelSpan?.SetTag(StatechartDiagnostics.Tags.CorrelationKey, reference);
        try
        {
            var terminated = await CancelByType(host, EscalationBridgeWorkflow.Id, reference).ConfigureAwait(false);
            terminated += await CancelByType(host, EscalationTimerWorkflow.Id, reference).ConfigureAwait(false);

            if (terminated > 0)
                host.Logger.LogInformation(
                    "Cancelled {Count} armed escalation instance(s) for reference '{Reference}' (decision won before the deadline).",
                    terminated, reference);
        }
        catch (Exception ex)
        {
            // The exception is swallowed (a failed cancel degrades to a benign leak, never a failed
            // transition -- see remarks) so the span is the ONLY trace-side signal it happened: mark
            // it Error, or a failed cancel would dispose looking exactly like a successful one.
            cancelSpan?.SetStatus(ActivityStatusCode.Error, ex.Message);
            host.Logger.LogWarning(
                ex,
                "EscalationCancellation: failed to cancel the armed timer/bridge pair for reference " +
                "'{Reference}' -- leaving it as a benign leak (it will wake and no-op harmlessly, or " +
                "sit parked until its own delay elapses) rather than risk the transition that just " +
                "committed.",
                reference);
        }
    }

    private static async Task<int> CancelByType(IWorkflowHost host, string workflowId, string reference)
    {
        var terminated = 0;
#pragma warning disable CS0612 // Obsolete: the only public instance-query API with server-side filters
        // (status, type) -- there is no reference parameter on this API (see TerminateByReferenceSpikeTests'
        // remarks for the full finding); Reference is matched client-side below instead.
        var runnable = await host.PersistenceStore.GetWorkflowInstances(
            WorkflowStatus.Runnable, workflowId, null, null, 0, FetchCap).ConfigureAwait(false);
#pragma warning restore CS0612

        foreach (var instance in runnable.Where(i => i.Reference == reference))
        {
            // WorkflowController.TerminateWorkflow takes workflow-core's own internal per-instance
            // lock before it will flip the status -- the same lock the host's background executor
            // can be holding while it re-polls this (parked, but still "active") instance
            // (TerminateByReferenceSpikeTests documents this race directly against real Postgres).
            // A single attempt can lose that race; retry a bounded number of times rather than
            // leaving a cancellable pair to leak because of a transient lock miss.
            for (var attempt = 0; attempt < MaxTerminateAttempts; attempt++)
            {
                if (await host.TerminateWorkflow(instance.Id).ConfigureAwait(false))
                {
                    terminated++;
                    break;
                }

                await Task.Delay(50).ConfigureAwait(false);
            }
        }

        return terminated;
    }
}
