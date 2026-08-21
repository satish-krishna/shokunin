using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using Shokunin.Modules.Workflows.Infrastructure.Triage;
using Shokunin.SharedKernel;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;

namespace Shokunin.Modules.Workflows;

/// <summary>
/// This module's OWN registrations only -- steps and the loader/binder/schema-provider singletons.
/// Provider persistence -- workflow-core's persistence provider, the shared store resource
/// (<c>IMongoDatabase</c> or <c>StatechartDbContext</c>), and this module's
/// <see cref="ITriageDecisionStore"/> implementation -- is wired EXPLICITLY at the composition root
/// (<c>Shokunin.Host</c>'s <c>Program.cs</c>), never here and never via an auto-discovered
/// <c>IModule</c> (ADR-0021 / persistence-provider-rework Task 8): a process that references more
/// than one provider's persistence assembly (as the integration test project does, for the direct-
/// instantiation contract tests) would otherwise have every discovered provider module register
/// itself, wiring two backends into one host. This module keeps only the
/// <see cref="ITriageDecisionStore"/> *port* (in <c>Domain/</c>), never a provider implementation
/// (ADR-0021's day-one module-store split).
/// </summary>
internal sealed class WorkflowsModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WorkflowsOptions>().BindConfiguration("Workflows");

        // A sibling top-level section, not nested under "Workflows" -- read lazily by
        // InProcessKataLauncher (Task 10), never eagerly here, so the host boots even when this
        // section is absent entirely (every test that never routes through kata-launch).
        services.AddOptions<KataOptions>().BindConfiguration("Kata");

        // The library's host-integration contract (NOTES.md), transcribed into the module.
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["kata-launch"] = typeof(KataLaunchStep),
            ["noop-route"] = typeof(NoopRouteStep),
            ["record-escalation"] = typeof(RecordEscalationStep),
            ["record-remediation"] = typeof(RecordRemediationStep),
        }));
        services.AddSingleton<ShokuninDefinitionLoader>();       // DI-resolved: writes/reads share one store instance
        services.AddSingleton<StepErrorPolicyEnforcer>();

        // Steps are DI-constructed transients -- the library's primary construction path.
        services.AddTransient<KataLaunchStep>();
        services.AddTransient<NoopRouteStep>();
        services.AddTransient<RecordEscalationStep>();
        services.AddTransient<RecordRemediationStep>();

        // The real kata runner (Task 10): spawns the kata binary, reads result.json, and
        // publishes the outcome on "kata.done" to resume the workflow parked on the waitFor
        // step. See InProcessKataLauncher's remarks for the never-hang and boot-safety contracts.
        services.AddTransient<IKataLauncher, InProcessKataLauncher>();

        services.AddHostedService<WorkflowsInitializer>();
    }
}
