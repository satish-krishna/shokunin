using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Modules.Workflows.Infrastructure;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using Shokunin.Modules.Workflows.Infrastructure.Triage;
using Shokunin.SharedKernel;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using WorkflowCore.Interface;   // AddWorkflow / UseMongoDB / UsePollInterval extension methods
using WorkflowCore.Models;

namespace Shokunin.Modules.Workflows;

internal sealed class WorkflowsModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration["Workflows:ConnectionString"]
            ?? throw new InvalidOperationException("Workflows:ConnectionString is not configured.");
        var databaseName = configuration["Workflows:DatabaseName"] ?? "shokunin";

        services.AddOptions<WorkflowsOptions>().BindConfiguration("Workflows");

        // A sibling top-level section, not nested under "Workflows" -- read lazily by
        // InProcessKataLauncher (Task 10), never eagerly here, so the host boots even when this
        // section is absent entirely (every test that never routes through kata-launch).
        services.AddOptions<KataOptions>().BindConfiguration("Kata");

        services.AddWorkflow(options =>
        {
            options.UseMongoDB(connectionString, databaseName);
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });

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

        // The toy record store shares the same Mongo instance workflow-core persists to. The client
        // is a thread-safe, long-lived handle (the driver's guidance), so it is a singleton.
        services.AddSingleton<IMongoClient>(new MongoClient(connectionString));
        services.AddSingleton<IToyRecordStore, MongoToyRecordStore>();
        services.AddSingleton<ITriageDecisionStore, MongoTriageDecisionStore>();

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
