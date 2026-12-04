using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// Startup recovery pass for orphaned deadline timers: finds every non-terminal entity whose
/// current state declares a <see cref="DeadlineDefinition"/> and lacks a live
/// <see cref="EscalationTimerWorkflow"/> + <see cref="EscalationBridgeWorkflow"/> pair for its
/// current entry epoch (<see cref="EntityInstance.Seq"/>), then either fires the deadline event
/// immediately (if the deadline has already elapsed) or re-arms the missing pair for the remaining
/// duration.
/// </summary>
/// <remarks>
/// Closes the restart durability gap when WorkflowCore keeps instances in memory (such as the
/// FileSystem provider): if the host stops while an entity is waiting in a deadline-bearing state,
/// WorkflowCore's in-memory store starts empty on the next boot and the deadline would never fire.
/// Re-arming on startup is safe and idempotent across all providers because
/// <see cref="StatechartDispatcher.Dispatch"/> epoch-gates every timeout fire on
/// <see cref="StateEvent.ArmedSeq"/>.
/// </remarks>
public sealed class DeadlineStartupRecovery
{
    private const int EntityPageSize = 200;
    private const int WorkflowPageSize = 1000;

    private static readonly EntityStatus[] NonTerminalStatuses =
    [
        EntityStatus.WaitingOnHuman,
        EntityStatus.InProgress,
    ];

    private static readonly WorkflowStatus[] LiveWorkflowStatuses =
    [
        WorkflowStatus.Runnable,
        WorkflowStatus.Suspended,
    ];

    private readonly IPersistenceProvider _persistence;
    private readonly IWorkflowHost _host;
    private readonly IStatechartDispatcher _dispatcher;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly StatechartCatalog _catalog;
    private readonly IEntityLock _entityLock;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<DeadlineStartupRecovery> _logger;

    public DeadlineStartupRecovery(
        IPersistenceProvider persistence,
        IWorkflowHost host,
        IStatechartDispatcher dispatcher,
        IServiceScopeFactory scopeFactory,
        StatechartCatalog catalog,
        IEntityLock entityLock,
        Func<DateTimeOffset> clock,
        ILogger<DeadlineStartupRecovery> logger)
    {
        _persistence = persistence;
        _host = host;
        _dispatcher = dispatcher;
        _scopeFactory = scopeFactory;
        _catalog = catalog;
        _entityLock = entityLock;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// Scans non-terminal entities for missing deadline timers and either fires overdue deadlines
    /// immediately or re-arms them for their remaining duration. Returns the number of deadlines
    /// recovered (re-armed or fired immediately).
    /// </summary>
    public async Task<int> RecoverOrphanedDeadlines(CancellationToken ct = default)
    {
        var candidates = await LoadNonTerminalEntities(ct).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return 0;
        }

        var liveTimers = await CollectLiveReferences(EscalationTimerWorkflow.Id, ct).ConfigureAwait(false);
        var liveBridges = await CollectLiveReferences(EscalationBridgeWorkflow.Id, ct).ConfigureAwait(false);
        var recovered = 0;

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();

            var correlationKey = EscalationTimerWorkflow.CorrelationKey(candidate.Id, candidate.Seq);
            var hasTimer = liveTimers.Contains(correlationKey);
            var hasBridge = liveBridges.Contains(correlationKey);
            if (hasTimer && hasBridge)
            {
                continue;
            }

            try
            {
                var compiled = await _catalog.Get(candidate, ct).ConfigureAwait(false);
                if (!compiled.Definition.States.TryGetValue(candidate.State, out var state)
                    || state.Terminal
                    || state.Deadline is null)
                {
                    continue;
                }

                var duration = EscalationTimerWorkflow.ParseAfterString(state.Deadline.After);

                DateTimeOffset enteredAt;
                EntityInstance? snapshot;
                using (var scope = _scopeFactory.CreateScope())
                {
                    var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
                    snapshot = store.Load(candidate.Id);
                    if (snapshot is null
                        || snapshot.Seq != candidate.Seq
                        || !string.Equals(snapshot.State, candidate.State, StringComparison.Ordinal)
                        || snapshot.Status is EntityStatus.Completed or EntityStatus.Failed)
                    {
                        continue;
                    }

                    enteredAt = EscalationArming.ResolveEnteredAt(snapshot, store);
                }

                var remaining = duration - (_clock() - enteredAt);
                if (remaining <= TimeSpan.Zero && !hasTimer)
                {
                    // Dispatch acquires the per-entity lock itself and enforces ArmedSeq == current.Seq,
                    // so never hold _entityLock across this call.
                    var outcome = await _dispatcher.Dispatch(
                        snapshot.Id,
                        new StateEvent(state.Deadline.Emit, ArmedSeq: snapshot.Seq)).ConfigureAwait(false);

                    if (outcome != DispatchOutcome.DroppedStale)
                    {
                        recovered++;
                        _logger.LogInformation(
                            "DeadlineStartupRecovery: fired overdue deadline '{Emit}' immediately for entity {EntityId} "
                            + "in state {State} (seq {Seq}, outcome {Outcome}).",
                            state.Deadline.Emit, snapshot.Id, snapshot.State, snapshot.Seq, outcome);
                    }

                    continue;
                }

                var lockKey = $"{candidate.EntityType}:{candidate.Id}";
                await using var handle = await _entityLock.Acquire(lockKey, TimeSpan.FromSeconds(30), ct)
                    .ConfigureAwait(false);

                EntityInstance? current;
                using (var scope = _scopeFactory.CreateScope())
                {
                    var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
                    current = store.Load(candidate.Id);
                    if (current is null
                        || current.Seq != candidate.Seq
                        || !string.Equals(current.State, candidate.State, StringComparison.Ordinal)
                        || current.Status is EntityStatus.Completed or EntityStatus.Failed)
                    {
                        continue;
                    }

                    enteredAt = EscalationArming.ResolveEnteredAt(current, store);
                }

                remaining = duration - (_clock() - enteredAt);
                await EscalationArming.ArmPair(
                    _host,
                    current.Id,
                    current.State,
                    current.Seq,
                    EscalationArming.FormatRemaining(remaining),
                    state.Deadline.Emit,
                    _logger,
                    armBridge: !hasBridge,
                    armTimer: !hasTimer).ConfigureAwait(false);

                liveBridges.Add(correlationKey);
                liveTimers.Add(correlationKey);
                recovered++;

                _logger.LogInformation(
                    "DeadlineStartupRecovery: re-armed deadline '{Emit}' for entity {EntityId} in state {State} "
                    + "(seq {Seq}, remaining {Remaining}).",
                    state.Deadline.Emit, current.Id, current.State, current.Seq, remaining);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "DeadlineStartupRecovery: failed to recover deadline for entity {EntityId} in state {State} (seq {Seq}).",
                    candidate.Id, candidate.State, candidate.Seq);
            }
        }

        return recovered;
    }

    private async Task<List<EntityInstance>> LoadNonTerminalEntities(CancellationToken ct)
    {
        var results = new List<EntityInstance>();

        foreach (var status in NonTerminalStatuses)
        {
            EntityKey? cursor = null;
            while (true)
            {
                using var scope = _scopeFactory.CreateScope();
                var query = scope.ServiceProvider.GetRequiredService<IEntityQuery>();
                var page = await query.Query(
                    new EntityQuery(
                        EntityType: null,
                        State: null,
                        Status: status,
                        Sort: EntitySort.Id,
                        Order: SortOrder.Asc,
                        After: cursor,
                        Limit: EntityPageSize),
                    ct).ConfigureAwait(false);

                results.AddRange(page.Items);

                if (page.Next is null)
                {
                    break;
                }

                cursor = page.Next;
            }
        }

        return results;
    }

    private async Task<HashSet<string>> CollectLiveReferences(string workflowId, CancellationToken ct)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);

        foreach (var status in LiveWorkflowStatuses)
        {
            var skip = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

#pragma warning disable CS0612 // Obsolete: the only public instance-query API with server-side status/type filters.
                var instances = await _persistence
                    .GetWorkflowInstances(status, workflowId, null, null, skip, WorkflowPageSize)
                    .ConfigureAwait(false);
#pragma warning restore CS0612

                var count = 0;
                foreach (var inst in instances)
                {
                    count++;
                    if (!string.IsNullOrEmpty(inst.Reference))
                    {
                        references.Add(inst.Reference);
                    }
                }

                if (count < WorkflowPageSize)
                {
                    break;
                }

                skip += count;
            }
        }

        return references;
    }
}
