using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WorkflowCore.Interface;
using WorkflowCore.Models.LifeCycleEvents;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// Task 5 of the activity-spine slice A (2026-08-22): the FAST PATH. Subscribes to
/// <see cref="ILifeCycleEventHub"/> and routes each <see cref="WorkflowCompleted"/>/
/// <see cref="WorkflowTerminated"/> notification whose <c>Reference</c> is an activity-spine
/// reference (<see cref="ActivityConventions.TryParseReference"/>) to <see cref="ActivityOutcomeDispatcher"/>
/// -- low latency, in-memory, best-effort. Deployment is multi-pod, so this is not the only path: a
/// periodic persistence sweep (<see cref="ActivitySweep"/>, Task 6) is the durable backstop for a
/// notification this subscriber missed (host down at completion time, per the spike's A2 finding) or
/// dropped -- including a dispatch that itself throws, per the fold-in below.
/// </summary>
public sealed class ActivityLifecycleSubscriber
{
    private readonly ILifeCycleEventHub _hub;
    private readonly ActivityOutcomeDispatcher _outcomes;
    private readonly ILogger<ActivityLifecycleSubscriber> _logger;

    public ActivityLifecycleSubscriber(
        ILifeCycleEventHub hub, ActivityOutcomeDispatcher outcomes, ILogger<ActivityLifecycleSubscriber> logger)
    {
        _hub = hub;
        _outcomes = outcomes;
        _logger = logger;
    }

    /// <summary>Call once at host setup, before or after <c>host.Start()</c>.</summary>
    public void Subscribe() => _hub.Subscribe(OnEvent);

    private void OnEvent(LifeCycleEvent e)
    {
        // Off-stack (Task.Run): the per-entity lock (inside StatechartDispatcher.Dispatch) is
        // non-reentrant, so dispatch must never run on the hub's callback stack synchronously (see
        // OffStackDispatchInvariantTests). Best-effort: any drop here is reconciled by the periodic
        // sweep (Task 6).
        //
        // Fold-in (Task 5 review, Minor): StatechartDispatcher.Dispatch's lock-acquire and epoch-gate
        // read happen BEFORE its own try/catch, so a transient DB/lock error there would otherwise
        // vanish with no log -- this try/catch does not change the best-effort contract (the sweep
        // still reconciles either way), it just makes a fast-path miss visible instead of silent.
        if (e is WorkflowCompleted c && ActivityConventions.TryParseReference(c.Reference, out var id, out var ep))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _outcomes.DispatchCompletion(c.WorkflowInstanceId, id, ep).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Fast-path dispatch for activity completion {Instance} failed; the sweep will reconcile.",
                        c.WorkflowInstanceId);
                }
            });
        }
        else if (e is WorkflowTerminated t && ActivityConventions.TryParseReference(t.Reference, out var fid, out var fep))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _outcomes.DispatchFailure(fid, fep).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Fast-path dispatch for activity failure {Instance} failed; the sweep will reconcile.",
                        t.WorkflowInstanceId);
                }
            });
        }
    }
}
