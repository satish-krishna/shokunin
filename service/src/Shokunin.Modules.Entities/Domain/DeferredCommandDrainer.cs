using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// Drains <see cref="CommandStatus.Deferred"/> commands in FIFO order whenever an entity settles or
/// transitions (via <see cref="IEntityTransitionObserver"/>), and recovers any deferred commands
/// left on disk/database on host startup.
/// </summary>
public sealed class DeferredCommandDrainer(
    IServiceScopeFactory scopeFactory,
    Func<DateTimeOffset> clock,
    ILogger<DeferredCommandDrainer> logger) : IEntityTransitionObserver
{
    private readonly ConcurrentDictionary<string, EntityDrainSlot> _slots = new(StringComparer.Ordinal);

    public Task OnEntityChanged(string entityId, DispatchOutcome outcome) =>
        DrainEntityAsync(entityId, CancellationToken.None);

    /// <summary>
    /// Drains all <see cref="CommandStatus.Deferred"/> commands currently queued for
    /// <paramref name="entityId"/> in FIFO order until either the queue is empty or the entity is
    /// back in an <see cref="EntityStatus.InProgress"/> state that does not handle the next command.
    /// </summary>
    public async Task DrainEntityAsync(string entityId, CancellationToken ct = default)
    {
        var slot = _slots.GetOrAdd(entityId, static _ => new EntityDrainSlot());
        Interlocked.Exchange(ref slot.PendingSignals, 1);

        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (Interlocked.Exchange(ref slot.PendingSignals, 0) != 0)
            {
                ct.ThrowIfCancellationRequested();

                using var scope = scopeFactory.CreateScope();
                var commands = scope.ServiceProvider.GetRequiredService<ICommandStore>();
                var entities = scope.ServiceProvider.GetRequiredService<IEntityStore>();
                var dispatcher = scope.ServiceProvider.GetRequiredService<IStatechartDispatcher>();

                var deferred = await commands.ListDeferred(entityId, ct).ConfigureAwait(false);
                if (deferred.Count == 0)
                {
                    break;
                }

                var entity = entities.Load(entityId);
                if (entity is null)
                {
                    var nowMissing = clock().UtcDateTime;
                    foreach (var cmd in deferred)
                    {
                        await commands.Resolve(
                            cmd.CommandId,
                            CommandStatus.Error,
                            $"Entity '{entityId}' was not found when draining deferred command.",
                            nowMissing,
                            ct).ConfigureAwait(false);
                    }

                    break;
                }

                foreach (var cmd in deferred)
                {
                    ct.ThrowIfCancellationRequested();

                    var now = clock().UtcDateTime;
                    var claimed = await commands.TryClaim(
                        cmd.CommandId, now, now - CommandSubmitter.StaleClaimThreshold, ct).ConfigureAwait(false);
                    if (!claimed.IsSuccess || !claimed.Value)
                    {
                        continue;
                    }

                    var preSeq = entities.Load(entityId)?.Seq;
                    JsonObject? payload = null;
                    if (!string.IsNullOrWhiteSpace(cmd.PayloadJson))
                    {
                        payload = JsonNode.Parse(cmd.PayloadJson)?.AsObject();
                    }

                    DispatchOutcome outcome;
                    try
                    {
                        outcome = await dispatcher.Dispatch(
                            entityId,
                            new StateEvent(cmd.EventType, payload, cmd.Actor)).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "DeferredCommandDrainer: dispatch of deferred command {CommandId} ({EventType}) "
                            + "for entity {EntityId} threw; leaving InFlight for stale-claim recovery.",
                            cmd.CommandId, cmd.EventType, entityId);
                        break;
                    }

                    if (outcome == DispatchOutcome.Deferred)
                    {
                        await commands.Defer(cmd.CommandId, ct).ConfigureAwait(false);

                        // Close the lost-wakeup race: if the entity already settled or advanced while
                        // we were deferring, schedule one more pass immediately; otherwise pause here
                        // to preserve FIFO ordering until the in-flight activity settles.
                        var after = entities.Load(entityId);
                        if (after is not null && (after.Status != EntityStatus.InProgress || after.Seq != preSeq))
                        {
                            Interlocked.Exchange(ref slot.PendingSignals, 1);
                        }

                        break;
                    }

                    await commands.Resolve(
                        cmd.CommandId,
                        CommandSubmitter.StatusFor(outcome),
                        CommandSubmitter.DetailFor(outcome),
                        clock().UtcDateTime,
                        ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>
    /// Startup recovery pass: finds every entity with persisted <see cref="CommandStatus.Deferred"/>
    /// commands and triggers a drain pass for each. Entities that already settled before the previous
    /// host stopped drain immediately; entities whose activity is still in flight remain deferred
    /// until that activity finishes.
    /// </summary>
    public async Task<int> RecoverDeferredCommands(CancellationToken ct = default)
    {
        string[] entityIds;
        using (var scope = scopeFactory.CreateScope())
        {
            var commands = scope.ServiceProvider.GetRequiredService<ICommandStore>();
            var allDeferred = await commands.ListAllDeferred(ct).ConfigureAwait(false);
            entityIds = allDeferred.Select(c => c.EntityId).Distinct(StringComparer.Ordinal).ToArray();
        }

        foreach (var entityId in entityIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await DrainEntityAsync(entityId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "DeferredCommandDrainer: failed to recover deferred commands for entity {EntityId}.",
                    entityId);
            }
        }

        return entityIds.Length;
    }

    private sealed class EntityDrainSlot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int PendingSignals;
    }
}
