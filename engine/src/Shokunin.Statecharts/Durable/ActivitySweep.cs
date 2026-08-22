using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// Task 6 of the activity-spine slice A (2026-08-22): the DURABLE source of truth for an activity's
/// outcome, reconciling what <see cref="ActivityLifecycleSubscriber"/> (Task 5's in-memory, best-effort
/// fast path) missed -- a completion that fired while a pod was down, or a fast-path dispatch that
/// itself failed (see that class's Task.Run fold-in). Deployment is multi-pod, so leader election is
/// deliberately NOT built here: every host runs its own sweep, and redundancy is made safe (not merely
/// tolerated) by the same epoch gate <see cref="StatechartDispatcher.Dispatch"/> already enforces --
/// two pods sweeping the same terminal instance, or a sweep racing the live subscriber, is a no-op
/// duplicate dispatch, never a double-advance.
/// </summary>
/// <remarks>
/// <see cref="ReconcileTerminal"/> uses the same <c>[Obsolete]</c>-but-functional
/// <c>GetWorkflowInstances(status, type, createdFrom, createdTo, skip, take)</c> overload
/// <see cref="EscalationCancellation"/> already relies on for a server-side status filter -- there is
/// no reference-indexed or entity-indexed query in workflow-core 3.14.0's public API, so every terminal
/// instance (activity or not -- <c>TransitionWorkflow</c>/<c>EscalationTimerWorkflow</c>/
/// <c>EscalationBridgeWorkflow</c> instances complete too) is fetched and filtered client-side via
/// <see cref="ActivityConventions.TryParseReference"/>. Follow-up noted in the brief but NOT built here:
/// over a long-lived cluster this wants a <c>createdFrom</c> time-window or purge-on-dispatch instead of
/// the flat 1000-row cap -- fine for Slice A.
/// </remarks>
public sealed class ActivitySweep
{
    private readonly IPersistenceProvider _persistence;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ActivityOutcomeDispatcher _outcomes;
    private readonly ILogger<ActivitySweep> _logger;

    public ActivitySweep(
        IPersistenceProvider persistence,
        IServiceScopeFactory scopeFactory,
        ActivityOutcomeDispatcher outcomes,
        ILogger<ActivitySweep> logger)
    {
        _persistence = persistence;
        _scopeFactory = scopeFactory;
        _outcomes = outcomes;
        _logger = logger;
    }

    /// <summary>
    /// One reconciliation pass over both terminal statuses an activity instance can settle into. Tests
    /// call this directly (no host loop needed to prove recovery); production wires <see cref="Start"/>
    /// at host setup instead.
    /// </summary>
    public async Task SweepOnce()
    {
        await ReconcileTerminal(WorkflowStatus.Complete).ConfigureAwait(false);
        await ReconcileTerminal(WorkflowStatus.Terminated).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <see cref="SweepOnce"/> on a fixed <paramref name="interval"/> until
    /// <paramref name="ct"/> is cancelled. Call once at host setup (production); tests exercise
    /// <see cref="SweepOnce"/> directly instead of this loop, so its cadence is irrelevant to
    /// correctness -- it only bounds how stale the backstop can be for the case the fast path missed.
    /// </summary>
    public async Task Start(TimeSpan interval, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SweepOnce().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // A single bad pass (transient DB/lock error) must not kill the loop -- the next tick
                // retries. Never let the backstop itself become the thing that silently stops working.
                _logger.LogWarning(ex, "ActivitySweep: a sweep pass failed; the next scheduled pass will retry.");
            }

            try
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown -- fall through and let the loop condition exit.
            }
        }
    }

    private async Task ReconcileTerminal(WorkflowStatus status)
    {
#pragma warning disable CS0612 // Obsolete: the only public instance-query API with a server-side status
        // filter (see EscalationCancellation's identical suppression) -- there is no reference- or
        // entity-indexed query in workflow-core 3.14.0's public API, so activity instances are filtered
        // from the full terminal set client-side below via ActivityConventions.TryParseReference.
        var instances = await _persistence.GetWorkflowInstances(status, null, null, null, 0, 1000)
            .ConfigureAwait(false);
#pragma warning restore CS0612

        foreach (var inst in instances)
        {
            if (!ActivityConventions.TryParseReference(inst.Reference, out var entityId, out var epoch))
                continue; // not an activity-spine instance (a transition/escalation instance, etc.)

            using var scope = _scopeFactory.CreateScope();
            var entity = scope.ServiceProvider.GetRequiredService<IEntityStore>().Load(entityId);

            // Idempotency: the entity has already moved past this launch epoch (dispatched by the live
            // subscriber, a previous sweep pass, or another pod's sweep), or no longer exists -- skip.
            if (entity is null || entity.Seq != epoch)
                continue;

            if (status == WorkflowStatus.Complete)
                await _outcomes.DispatchCompletion(inst.Id, entityId, epoch).ConfigureAwait(false);
            else
                await _outcomes.DispatchFailure(entityId, epoch).ConfigureAwait(false);
        }
    }
}
