using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Discovery.Domain;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Statecharts.Durable;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using WorkflowCore.Interface;

namespace Shokunin.Hosting;

/// <summary>
/// Unified host lifecycle service for both WorkflowCore and the Shokunin statechart runtime.
/// Co-locating startup with <c>Shokunin.Hosting</c>'s service registrations closes ADR-0032's
/// split-lifecycle wrinkle: a host cannot register statechart services without also starting them.
/// </summary>
internal sealed class ShokuninRuntimeHostedService(
    IWorkflowHost host,
    IWorkflowRegistry registry,
    StepErrorPolicyEnforcer enforcer,
    ILogger<ShokuninRuntimeHostedService> logger,
    ActivityLifecycleSubscriber activitySubscriber,
    ActivityStartupRecovery activityStartupRecovery,
    DeadlineStartupRecovery deadlineStartupRecovery,
    DeferredCommandDrainer deferredCommandDrainer,
    ParentNotificationCoordinator parentNotificationCoordinator,
    ActivitySweep activitySweep,
    IServiceScopeFactory scopeFactory,
    ShokuninDefinitionLoader workflowLoader,
    IWorkflowDefinitionRegistrar workflowRegistrar,
    ICodeWorkflowRegistry codeWorkflows,
    ShokuninRuntimeOptions options) : IHostedService
{
    private const int CatalogPageSize = 200;

    private readonly CancellationTokenSource _sweepCancellation = new();
    private bool _started;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // All three hand-built statechart workflow definitions are registered together before the
        // workflow host starts. Missing either escalation definition would leave deadline-bearing
        // states silently stalled on entry.
        RegisterIfAbsent(TransitionWorkflow.Build());
        RegisterIfAbsent(EscalationTimerWorkflow.Build());
        RegisterIfAbsent(EscalationBridgeWorkflow.Build());

        foreach (var codeWorkflow in codeWorkflows.GetAll())
        {
            RegisterIfAbsent(codeWorkflow.Definition);
        }

        if (options.LoadCatalogWorkflowsOnStartup)
        {
            await LoadCatalogWorkflowsAsync(cancellationToken);
        }

        host.OnStepError += enforcer.Handle;
        host.Start();
        _started = true;

        // Subscribe to the lifecycle event hub so completed activity workflows route their outcome
        // back into the statechart immediately; ActivitySweep reconciles anything missed.
        activitySubscriber.Subscribe();

        // Relaunch any InProgress entity whose activity workflow instance was lost across a process
        // restart (for example when WorkflowCore runs in memory on the FileSystem provider).
        await activityStartupRecovery.RecoverOrphanedActivities(cancellationToken);

        // Re-arm (or fire immediately if elapsed) any non-terminal entity's deadline timer whose
        // WorkflowCore timer/bridge pair was lost across a host restart.
        await deadlineStartupRecovery.RecoverOrphanedDeadlines(cancellationToken);

        // Drain any deferred commands left pending across a host restart for entities that already
        // settled; commands for entities whose activity is still running remain deferred until it
        // finishes.
        await deferredCommandDrainer.RecoverDeferredCommands(cancellationToken);

        // Reconcile parent entities against live child rollups in case a child committed just
        // before the previous host stopped and its upward child.changed notification was lost.
        await parentNotificationCoordinator.ReconcileParentsAsync(cancellationToken);

        // Start returns a Task that only completes on cancellation, so it is deliberately not awaited.
        _ = activitySweep.Start(options.SweepInterval, _sweepCancellation.Token);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_started)
        {
            _sweepCancellation.Dispose();
            return Task.CompletedTask;
        }

        _sweepCancellation.Cancel();

        try
        {
            host.Stop();
        }
        catch (Exception ex)
        {
            // workflow-core stops LifeCycleEventPublisher twice by construction (once via
            // _backgroundTasks, once via _lifeCycleEventHub.Stop()), and its Stop() is not
            // idempotent, throwing NullReferenceException or ObjectDisposedException wrapped in
            // AggregateException depending on shutdown timing. Keep the catch broad on shutdown
            // only so remaining IHostedServices still tear down cleanly, and log in full.
            logger.LogWarning(
                ex,
                "Ignored a workflow-core shutdown fault from LifeCycleEventPublisher.Stop(); "
                + "the host is stopping and the publisher is stopped twice by workflow-core's own registration.");
        }

        _sweepCancellation.Dispose();
        return Task.CompletedTask;
    }

    private void RegisterIfAbsent(WorkflowCore.Models.WorkflowDefinition definition)
    {
        if (!registry.IsRegistered(definition.Id, definition.Version))
        {
            registry.RegisterWorkflow(definition);
        }
    }

    private async Task LoadCatalogWorkflowsAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetService<IDefinitionStore>();
        if (store is null)
        {
            return;
        }

        DefinitionKey? after = null;
        while (true)
        {
            var page = await store.List(
                new DefinitionQuery(
                    Kind: DefinitionKind.Workflow,
                    IncludeDeprecated: false,
                    Name: null,
                    Sort: DefinitionSort.Id,
                    Order: Shokunin.Statecharts.Runtime.SortOrder.Asc,
                    After: after,
                    Limit: CatalogPageSize),
                cancellationToken);

            foreach (var summary in page.Items)
            {
                var recordResult = await store.Get(summary.Id, summary.Version, cancellationToken);
                if (!recordResult.IsSuccess || recordResult.Value is null)
                {
                    continue;
                }

                try
                {
                    var workflow = workflowLoader.Load(recordResult.Value.Text);
                    workflowRegistrar.Register(workflow, replaceExisting: false);
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to load workflow definition '{DefinitionId}' (catalog version {CatalogVersion}) from catalog during host startup; skipping.",
                        summary.Id,
                        summary.Version);
                }
            }

            if (page.Next is null || page.Items.Count == 0)
            {
                break;
            }

            after = page.Next;
        }
    }
}
