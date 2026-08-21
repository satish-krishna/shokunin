using System.Linq;
using System.Threading.Tasks;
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
    /// rare cache-of-leaked-pairs, never a wrong cancellation.
    /// </summary>
    private const int FetchCap = 200;

    /// <summary>Bounded retries against workflow-core's own per-instance lock (see remarks below).</summary>
    private const int MaxTerminateAttempts = 10;

    /// <summary>
    /// Terminates the Runnable timer and bridge instances carrying <paramref name="reference"/>, if
    /// any are still Runnable (both are typically still armed and parked, but this tolerates either
    /// already having fired/completed/been terminated -- e.g. a retry after a partial failure).
    /// </summary>
    public static async Task CancelArmedPair(IWorkflowHost host, string reference)
    {
        await CancelByType(host, EscalationBridgeWorkflow.Id, reference).ConfigureAwait(false);
        await CancelByType(host, EscalationTimerWorkflow.Id, reference).ConfigureAwait(false);
    }

    private static async Task CancelByType(IWorkflowHost host, string workflowId, string reference)
    {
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
                    break;
                }

                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }
}
