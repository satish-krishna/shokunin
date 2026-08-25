using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shokunin.Modules.Definitions.Contracts;
using Shokunin.Statecharts.Durable;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using WorkflowCore.Interface;

namespace Shokunin.Modules.Workflows;

/// <summary>Owns the workflow-core host lifecycle inside the chassis. workflow-core's AddWorkflow
/// registers IWorkflowHost but starts nothing; the host must be started by hand, so this hosted
/// service does it — attaching the library's maxRetries enforcer and starting the host. Whatever
/// provider-specific setup persistence needs (for Mongo: the scoped JObject Bson serializer,
/// ADR-0006) is owned by the selected provider's adapter, called explicitly at the composition
/// root (Shokunin.Host's Program.cs, ADR-0021 / persistence-provider-rework Task 8) before
/// WebApplicationBuilder.Build() -- well before this hosted service's StartAsync -- so this type
/// does not call ScopedWorkflowDataSerialization.EnsureRegistered() or any other provider-specific
/// setup directly.</summary>
internal sealed class WorkflowsInitializer(
    IWorkflowHost host,
    IWorkflowRegistry registry,
    ShokuninDefinitionLoader loader,
    StepErrorPolicyEnforcer enforcer,
    ILogger<WorkflowsInitializer> logger,
    IServiceScopeFactory scopeFactory,
    ActivityLifecycleSubscriber activitySubscriber,
    ActivitySweep activitySweep) : IHostedService
{
    /// <summary>How stale the durable backstop is allowed to be. The fast path is the subscriber; this
    /// only bounds the delay for a completion the subscriber missed, so the cadence is a cost tradeoff
    /// rather than a correctness one.</summary>
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _sweepCancellation = new();

    private bool _started;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Seeded THROUGH the catalog rather than registered straight from the embedded resource, so the
        // catalog is exercised by a real definition at every boot instead of being decorative until
        // Slice 2. Publishing is content-hash idempotent, so a restart re-reads version 1 rather than
        // minting version 2 on every process start.
        //
        // A scope, because IDefinitionCatalog is scoped (it sits over a scoped EF context) and this is
        // a singleton IHostedService. Resolving a scoped service from the root provider throws under
        // ValidateScopes, which Program.cs turns on deliberately.
        using (var scope = scopeFactory.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<IDefinitionCatalog>();
            var entry = await catalog.PublishAndRead(
                "triage-workflow",
                "Workflow",
                ReadEmbeddedDefinition("triage-workflow.json"),
                cancellationToken);

            logger.LogInformation(
                "Registered workflow definition {DefinitionId} version {Version} from the catalog.",
                entry.Id, entry.Version);

            registry.RegisterWorkflow(loader.Load(entry.Text));
        }

        // THE STATECHART RUNTIME'S LIFECYCLE LIVES HERE, in an auto-discovered module, while its
        // SERVICES are registered at the composition root by HostComposition.AddStatechartRuntime.
        // The split is deliberate rather than an oversight: the services depend on which persistence
        // provider the composition root selected, and cannot be registered by a module that cannot see
        // that selection; the three lifecycle acts below (registering the transition and escalation
        // definitions, subscribing the activity spine, starting the sweep) all hang off workflow-core's
        // own host start and stop, which THIS module owns and no other place in the process does.
        //
        // The cost, stated plainly: a host composed WITHOUT this module would have every statechart
        // service registered and none of them started -- no transition workflow in the registry, no
        // activity outcome routed back, no sweep. Registered and fully inert. Moving these three acts
        // to an IHostedService owned alongside the registrations, ordered after workflow-core's host
        // start, is recorded in ROADMAP.md as a known structural wrinkle for a later slice.
        //
        // Hand-built, so they get none of the loader's ValidateStepConstructible protection: an
        // unregistered DI-dependent step here stalls the instance forever instead of throwing.
        // ApplyTransitionStep and EnterStateStep are registered explicitly at the composition root.
        //
        // All three are registered together, and the two escalation definitions are NOT optional.
        // EnterStateStep arms the timer/bridge pair on entry to ANY deadline-bearing state, via
        // IWorkflowHost.StartWorkflow, which throws for an unregistered definition id. That step is
        // ErrorBehavior.Terminate and it runs AFTER ApplyTransitionStep has already committed its
        // seq-fenced write, so a missing registration does not surface as a failed request: the
        // entity moves into the deadline-bearing state, the arming throws, the transition workflow
        // terminates, and the entity sits there with no timer armed and nothing to advance it.
        registry.RegisterWorkflow(TransitionWorkflow.Build());
        registry.RegisterWorkflow(EscalationTimerWorkflow.Build());
        registry.RegisterWorkflow(EscalationBridgeWorkflow.Build());

        host.OnStepError += enforcer.Handle;
        host.Start();
        _started = true;

        // Without the subscriber a completed activity workflow never routes its outcome back into the
        // statechart, and the entity sits in its activity state forever with nothing to advance it.
        // The sweep reconciles anything the best-effort subscriber drops.
        activitySubscriber.Subscribe();

        // Start returns a Task that only completes on cancellation, so it is deliberately not awaited:
        // awaiting it here would never let the host finish starting. StopAsync cancels it.
        _ = activitySweep.Start(SweepInterval, _sweepCancellation.Token);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        // Skip Stop() entirely when StartAsync never completed: workflow-core's own background
        // tasks (including the one below) are only wired up inside WorkflowHost.StartAsync, so
        // calling Stop() beforehand has nothing valid to tear down.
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
            // workflow-core 3.14.0 stops its lifecycle event publisher twice, by construction, and
            // the publisher's Stop() is not idempotent. From the decompiled assembly:
            //
            //   ServiceCollectionExtensions.AddWorkflow registers ONE instance under two contracts,
            //     services.AddSingleton<ILifeCycleEventPublisher, LifeCycleEventPublisher>();
            //     services.AddTransient<IBackgroundTask>(sp => sp.GetService<ILifeCycleEventPublisher>());
            //
            //   and WorkflowHost.StopAsync then stops it on both paths: once while iterating
            //   _backgroundTasks, and again via the separate `await _lifeCycleEventHub.Stop()`.
            //
            //   LifeCycleEventPublisher.Stop() runs `_outbox.CompleteAdding(); _dispatchTask.Wait();
            //   _dispatchTask = null;` so a second call dereferences a null task, and a call after
            //   the container has disposed the publisher hits a disposed BlockingCollection.
            //
            // The exception type therefore depends on shutdown ordering rather than on anything we
            // control. Linux CI has produced at least two: NullReferenceException (run 32614300433)
            // and ObjectDisposedException on BlockingCollection<LifeCycleEvent> (run 32615615267),
            // each wrapped in an AggregateException because IWorkflowHost.Stop() is a synchronous
            // wrapper over StopAsync(...).Wait(). An earlier version of this guard matched specific
            // types and missed the next one, twice. Enumerating them is a losing game.
            //
            // So the catch is deliberately broad, and it is scoped to shutdown only. An
            // IHostedService whose StopAsync throws aborts the remaining services' shutdown, which
            // is strictly worse than continuing: the process is going away either way. The
            // exception is logged in full so a genuinely new teardown failure stays visible.
            //
            // A no-op ILifeCycleEventPublisher is NOT an option: ActivityLifecycleSubscriber
            // (engine, ADR-0022) subscribes to ILifeCycleEventHub and routes WorkflowCompleted into
            // the statechart activity spine. The real fix is an idempotent decorator registered
            // over workflow-core's publisher; tracked separately, not done here.
            logger.LogWarning(
                ex,
                "Ignored a workflow-core 3.14.0 shutdown fault from LifeCycleEventPublisher.Stop(); "
                + "the host is stopping and the publisher is stopped twice by workflow-core's own registration.");
        }

        _sweepCancellation.Dispose();

        return Task.CompletedTask;
    }

    private static string ReadEmbeddedDefinition(string fileName)
    {
        var assembly = typeof(WorkflowsInitializer).Assembly;
        var resourceName = $"Shokunin.Modules.Workflows.{fileName}";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
