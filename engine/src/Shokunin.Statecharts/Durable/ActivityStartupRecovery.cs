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
/// Startup recovery pass for orphaned activities: finds every entity persisted with
/// <see cref="EntityStatus.InProgress"/> in a non-terminal activity-bearing state that has no
/// matching WorkflowCore activity instance (<see cref="ActivityConventions.BuildReference"/>) in
/// <see cref="IPersistenceProvider"/>, and relaunches that activity.
/// </summary>
/// <remarks>
/// Closes the restart durability gap when WorkflowCore runs in memory (such as the FileSystem
/// provider): if the host process dies while an activity is running, WorkflowCore's in-memory
/// persistence starts empty on the next boot so <see cref="ActivitySweep"/> has no workflow
/// instance to reconcile and the entity would wait forever. Activity launch is already at-least-once
/// (ADR-0014) and completion routing is epoch-gated on <see cref="EntityInstance.Seq"/>, so
/// relaunching an orphaned activity on startup is safe and idempotent.
/// </remarks>
public sealed class ActivityStartupRecovery
{
    private const int EntityPageSize = 200;
    private const int WorkflowPageSize = 1000;

    private static readonly WorkflowStatus[] ExistingInstanceStatuses =
    [
        WorkflowStatus.Runnable,
        WorkflowStatus.Suspended,
        WorkflowStatus.Complete,
        WorkflowStatus.Terminated,
    ];

    private readonly IPersistenceProvider _persistence;
    private readonly IWorkflowRegistry _registry;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly StatechartCatalog _catalog;
    private readonly IActivityLauncher _launcher;
    private readonly IEntityLock _entityLock;
    private readonly ILogger<ActivityStartupRecovery> _logger;

    public ActivityStartupRecovery(
        IPersistenceProvider persistence,
        IWorkflowRegistry registry,
        IServiceScopeFactory scopeFactory,
        StatechartCatalog catalog,
        IActivityLauncher launcher,
        IEntityLock entityLock,
        ILogger<ActivityStartupRecovery> logger)
    {
        _persistence = persistence;
        _registry = registry;
        _scopeFactory = scopeFactory;
        _catalog = catalog;
        _launcher = launcher;
        _entityLock = entityLock;
        _logger = logger;
    }

    /// <summary>
    /// Scans persisted <see cref="EntityStatus.InProgress"/> entities and relaunches any activity
    /// that has no live or terminal WorkflowCore instance for the entity's current launch epoch.
    /// Returns the number of activities relaunched.
    /// </summary>
    public async Task<int> RecoverOrphanedActivities(CancellationToken ct = default)
    {
        var candidates = await LoadInProgressEntities(ct).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return 0;
        }

        var existingReferences = await CollectExistingActivityReferences(ct).ConfigureAwait(false);
        var recovered = 0;

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();

            var reference = ActivityConventions.BuildReference(candidate.Id, candidate.Seq);
            if (existingReferences.Contains(reference))
            {
                continue;
            }

            try
            {
                var compiled = await _catalog.Get(candidate, ct).ConfigureAwait(false);
                if (!compiled.Definition.States.TryGetValue(candidate.State, out var state)
                    || state.Terminal
                    || state.Activity is null)
                {
                    continue;
                }

                if (_registry.GetDefinition(state.Activity, version: null) is null)
                {
                    _logger.LogWarning(
                        "ActivityStartupRecovery: skipping entity {EntityId} in state {State} (seq {Seq}) "
                        + "because activity workflow '{ActivityId}' is not registered.",
                        candidate.Id, candidate.State, candidate.Seq, state.Activity);
                    continue;
                }

                var lockKey = $"{candidate.EntityType}:{candidate.Id}";
                await using var handle = await _entityLock.Acquire(lockKey, TimeSpan.FromSeconds(30), ct)
                    .ConfigureAwait(false);

                EntityInstance? current;
                using (var scope = _scopeFactory.CreateScope())
                {
                    current = scope.ServiceProvider.GetRequiredService<IEntityStore>().Load(candidate.Id);
                }

                if (current is null
                    || current.Status != EntityStatus.InProgress
                    || current.Seq != candidate.Seq
                    || !string.Equals(current.State, candidate.State, StringComparison.Ordinal))
                {
                    continue;
                }

                await _launcher.Launch(state.Activity, current).ConfigureAwait(false);
                existingReferences.Add(reference);
                recovered++;

                _logger.LogInformation(
                    "ActivityStartupRecovery: relaunched orphaned activity '{ActivityId}' for entity {EntityId} "
                    + "in state {State} (seq {Seq}).",
                    state.Activity, current.Id, current.State, current.Seq);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "ActivityStartupRecovery: failed to recover orphaned activity for entity {EntityId} in state {State} (seq {Seq}).",
                    candidate.Id, candidate.State, candidate.Seq);
            }
        }

        return recovered;
    }

    private async Task<List<EntityInstance>> LoadInProgressEntities(CancellationToken ct)
    {
        var results = new List<EntityInstance>();
        EntityKey? cursor = null;

        while (true)
        {
            using var scope = _scopeFactory.CreateScope();
            var query = scope.ServiceProvider.GetRequiredService<IEntityQuery>();
            var page = await query.Query(
                new EntityQuery(
                    EntityType: null,
                    State: null,
                    Status: EntityStatus.InProgress,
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

        return results;
    }

    private async Task<HashSet<string>> CollectExistingActivityReferences(CancellationToken ct)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);

        foreach (var status in ExistingInstanceStatuses)
        {
            var skip = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

#pragma warning disable CS0612 // Obsolete: the only public instance-query API with a server-side status filter (see ActivitySweep).
                var instances = await _persistence
                    .GetWorkflowInstances(status, null, null, null, skip, WorkflowPageSize)
                    .ConfigureAwait(false);
#pragma warning restore CS0612

                var count = 0;
                foreach (var inst in instances)
                {
                    count++;
                    if (inst.Reference is not null
                        && ActivityConventions.TryParseReference(inst.Reference, out _, out _))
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
