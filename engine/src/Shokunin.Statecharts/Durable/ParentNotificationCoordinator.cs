using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// Coordinates bottom-up <see cref="ChildConventions.ChangedEvent"/> notifications from child
/// entities to their direct parent whenever a child is created or commits a state/status change.
/// </summary>
/// <remarks>
/// <para>
/// Implements <see cref="IEntityTransitionObserver"/> so every notification runs strictly off-stack
/// after the child's per-entity lock has been released, avoiding nested locks and deadlocks. Multi-level
/// propagation falls out naturally: when a parent transitions in response to
/// <see cref="ChildConventions.ChangedEvent"/>, its own commit invokes this observer again for its
/// own parent; if the parent does not transition, propagation stops.
/// </para>
/// <para>
/// Bursts of concurrent child updates under one parent are coalesced per parent id into a single
/// re-evaluation pass that inspects the live <see cref="ChildSummary"/> from the store under the
/// parent's lock. If a parent is currently <see cref="EntityStatus.InProgress"/> in a state that does
/// not handle <see cref="ChildConventions.ChangedEvent"/>, the coordinator defers re-evaluation until
/// the parent settles or transitions.
/// </para>
/// </remarks>
public sealed class ParentNotificationCoordinator(
    IServiceScopeFactory scopeFactory,
    StatechartCatalog catalog,
    ILogger<ParentNotificationCoordinator> logger) : IEntityTransitionObserver
{
    private readonly ConcurrentDictionary<string, ParentSlot> _slots = new(StringComparer.Ordinal);

    public async Task OnEntityCreated(string entityId)
    {
        var parentId = LoadParentId(entityId);
        if (parentId is not null)
        {
            await NotifyParentAsync(parentId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task OnEntityChanged(string entityId, DispatchOutcome outcome)
    {
        // If this entity itself previously deferred a child.changed notification while InProgress,
        // re-evaluate it now that it has transitioned or settled.
        if (_slots.TryGetValue(entityId, out var selfSlot)
            && Interlocked.Exchange(ref selfSlot.DeferredUntilSettled, 0) != 0)
        {
            await NotifyParentAsync(entityId, CancellationToken.None).ConfigureAwait(false);
        }

        var parentId = LoadParentId(entityId);
        if (parentId is not null)
        {
            await NotifyParentAsync(parentId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Dispatches a coalesced <see cref="ChildConventions.ChangedEvent"/> to
    /// <paramref name="parentId"/> when its pinned statechart declares at least one transition for
    /// <see cref="ChildConventions.ChangedEvent"/>.
    /// </summary>
    public async Task NotifyParentAsync(string parentId, CancellationToken ct = default)
    {
        var slot = _slots.GetOrAdd(parentId, static _ => new ParentSlot());
        Interlocked.Exchange(ref slot.PendingSignals, 1);

        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (Interlocked.Exchange(ref slot.PendingSignals, 0) != 0)
            {
                ct.ThrowIfCancellationRequested();

                using var scope = scopeFactory.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
                var parent = store.Load(parentId);
                if (parent is null)
                {
                    break;
                }

                CompiledStatechart compiled;
                try
                {
                    compiled = await catalog.Get(parent, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "ParentNotificationCoordinator: failed to resolve definition '{DefinitionId}' v{Version} for parent entity {ParentId}.",
                        parent.DefinitionId, parent.DefinitionVersion, parentId);
                    break;
                }

                // Skip parents whose statechart never listens to child.changed -- zero wasted
                // transition workflows for pure Tier-1 structural hierarchies.
                if (!compiled.Definition.States.Values.Any(s => s.On.ContainsKey(ChildConventions.ChangedEvent)))
                {
                    break;
                }

                var preSeq = parent.Seq;
                var dispatcher = scope.ServiceProvider.GetRequiredService<IStatechartDispatcher>();

                DispatchOutcome outcome;
                try
                {
                    outcome = await dispatcher.Dispatch(
                        parentId,
                        new StateEvent(ChildConventions.ChangedEvent)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "ParentNotificationCoordinator: dispatch of {EventType} to parent entity {ParentId} threw.",
                        ChildConventions.ChangedEvent, parentId);
                    break;
                }

                if (outcome == DispatchOutcome.Deferred)
                {
                    Interlocked.Exchange(ref slot.DeferredUntilSettled, 1);

                    // Close the lost-wakeup race: if the parent's in-flight activity already settled
                    // or advanced between Dispatch returning Deferred and setting the flag, schedule
                    // one more evaluation pass immediately.
                    var after = store.Load(parentId);
                    if (after is not null && (after.Status != EntityStatus.InProgress || after.Seq != preSeq))
                    {
                        Interlocked.Exchange(ref slot.DeferredUntilSettled, 0);
                        Interlocked.Exchange(ref slot.PendingSignals, 1);
                        continue;
                    }

                    break;
                }

                if (outcome == DispatchOutcome.Error)
                {
                    logger.LogWarning(
                        "ParentNotificationCoordinator: {EventType} for parent entity {ParentId} returned Error.",
                        ChildConventions.ChangedEvent, parentId);
                    break;
                }
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>
    /// Startup reconciliation pass: evaluates every entity that currently has direct children so any
    /// parent notification lost across a host crash or restart self-heals immediately. Because
    /// <see cref="ChildConventions.ChangedEvent"/> evaluates against the live store rollup, this pass
    /// is idempotent: parents already in the right state cleanly no-op.
    /// </summary>
    public async Task<int> ReconcileParentsAsync(CancellationToken ct = default)
    {
        IReadOnlyList<string> parentIds;
        using (var scope = scopeFactory.CreateScope())
        {
            var query = scope.ServiceProvider.GetService<IEntityQuery>();
            if (query is null)
            {
                return 0;
            }

            parentIds = await query.ListParentIds(ct).ConfigureAwait(false);
        }

        foreach (var parentId in parentIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await NotifyParentAsync(parentId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "ParentNotificationCoordinator: startup reconciliation failed for parent entity {ParentId}.",
                    parentId);
            }
        }

        return parentIds.Count;
    }

    private string? LoadParentId(string entityId)
    {
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        return store.Load(entityId)?.ParentId;
    }

    private sealed class ParentSlot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int PendingSignals;
        public int DeferredUntilSettled;
    }
}
