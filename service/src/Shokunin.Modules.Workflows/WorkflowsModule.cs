using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Modules.Workflows.Infrastructure;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using Shokunin.Modules.Workflows.Infrastructure.Triage;
using Shokunin.SharedKernel;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;

namespace Shokunin.Modules.Workflows;

/// <summary>
/// This module's OWN registrations only -- steps, the loader/binder/schema-provider singletons,
/// and (walking-skeleton scaffolding, out of ADR-0021's scope) the toy record store. Mongo
/// persistence -- workflow-core's Mongo provider, the shared <c>IMongoClient</c>/<c>IMongoDatabase</c>,
/// and this module's <see cref="ITriageDecisionStore"/> -- is wired by a SEPARATE module,
/// <c>Shokunin.Modules.Workflows.Persistence.Mongo.MongoTriagePersistenceModule</c> (see that type's
/// remarks for why it cannot live here: a circular project reference). This module keeps only the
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
            ["call-api"] = typeof(CallApiStep),
            ["write-record"] = typeof(WriteRecordStep),
            ["kata-launch"] = typeof(KataLaunchStep),
            ["noop-route"] = typeof(NoopRouteStep),
            ["record-escalation"] = typeof(RecordEscalationStep),
            ["record-remediation"] = typeof(RecordRemediationStep),
        }));
        services.AddSingleton<ShokuninDefinitionLoader>();       // DI-resolved: writes/reads share one store instance
        services.AddSingleton<StepErrorPolicyEnforcer>();

        // The toy record store shares the same Mongo instance workflow-core persists to -- the
        // shared IMongoClient itself is registered by MongoTriagePersistenceModule (see this
        // class's remarks), resolved here only by type at runtime, after all modules have
        // registered. ITriageDecisionStore's provider implementation is registered there too; this
        // module keeps only the port.
        services.AddSingleton<IToyRecordStore, MongoToyRecordStore>();

        services.AddHttpClient("toy-api");

        // Steps are DI-constructed transients -- the library's primary construction path.
        services.AddTransient<CallApiStep>();
        services.AddTransient<WriteRecordStep>();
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
