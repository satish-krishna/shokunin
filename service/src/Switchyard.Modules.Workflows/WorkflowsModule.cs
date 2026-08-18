using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Switchyard.SharedKernel;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Schemas;
using WorkflowCore.Interface;   // AddWorkflow / UseMongoDB / UsePollInterval extension methods
using WorkflowCore.Models;

namespace Switchyard.Modules.Workflows;

internal sealed class WorkflowsModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration["Workflows:ConnectionString"]
            ?? throw new InvalidOperationException("Workflows:ConnectionString is not configured.");
        var databaseName = configuration["Workflows:DatabaseName"] ?? "switchyard";

        services.AddOptions<WorkflowsOptions>().BindConfiguration("Workflows");

        services.AddWorkflow(options =>
        {
            options.UseMongoDB(connectionString, databaseName);
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });

        // The library's host-integration contract (NOTES.md), transcribed into the module.
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        // Empty for now -- Task 2 defines no step types ("No steps or definition yet"). This
        // registration itself cannot be deferred to Task 3, though: SwitchyardDefinitionLoader's
        // constructor requires an IStepTypeRegistry, and WorkflowsInitializer (a hosted service)
        // is genuinely constructed -- not just validated -- at host start, so a missing
        // registration fails boot outright (observed: "Unable to resolve service for type
        // 'IStepTypeRegistry' while attempting to activate 'SwitchyardDefinitionLoader'"), not
        // only under ValidateOnBuild. Task 3 replaces the empty dictionary with the real mapping.
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>()));
        services.AddSingleton<SwitchyardDefinitionLoader>();       // DI-resolved: writes/reads share one store instance
        services.AddSingleton<StepErrorPolicyEnforcer>();

        services.AddHostedService<WorkflowsInitializer>();
    }
}
