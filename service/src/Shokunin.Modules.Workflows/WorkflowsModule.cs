using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.SharedKernel;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;

namespace Shokunin.Modules.Workflows;

/// <summary>
/// This module's OWN registrations only -- the loader/binder/schema-provider singletons, step
/// registry, and workflow host lifecycle. Domain-specific workflow steps (such as Kata steps, now
/// packaged separately in <c>Kata.Workflows</c>) are registered by their respective hosts rather
/// than hardcoded into the domain-agnostic Shokunin service.
/// </summary>
internal sealed class WorkflowsModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WorkflowsOptions>().BindConfiguration("Workflows");

        // The library's host-integration contract (NOTES.md), transcribed into the module.
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>()));
        services.AddSingleton<ShokuninDefinitionLoader>();       // DI-resolved: writes/reads share one store instance
        services.AddSingleton<StepErrorPolicyEnforcer>();

        services.AddHostedService<WorkflowsInitializer>();
    }
}
