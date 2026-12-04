using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shokunin.SharedKernel;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Metadata;
using Shokunin.Workflows.Schemas;

namespace Shokunin.Modules.Workflows;

/// <summary>
/// Registers the core workflow engine services (loader, binders, schema provider, step error policy
/// store/enforcer, built-in step shape catalog, and a fallback empty <see cref="IStepTypeRegistry"/>
/// if the host did not register custom steps). Host startup and shutdown lifecycle (starting
/// <c>IWorkflowHost</c>, loading catalog workflows, and wiring the statechart activity spine) are
/// owned by <c>Shokunin.Hosting</c>.
/// </summary>
public sealed class WorkflowsModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WorkflowsOptions>().BindConfiguration("Workflows");

        // The library's host-integration contract (NOTES.md), transcribed into the module.
        // TryAddSingleton allows Shokunin.Hosting (or an embedding host) to supply its own step
        // registry populated via IShokuninBuilder.AddStep<T>(...) without colliding with this fallback.
        services.TryAddSingleton<IBinderRegistry>(new BinderRegistry());
        services.TryAddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.TryAddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.TryAddSingleton<IBuiltInStepShapeCatalog>(BuiltInStepShapeCatalog.Default);
        services.TryAddSingleton<IStepTypeRegistry>(new StepTypeRegistry(Array.Empty<StepRegistration>()));
        services.TryAddSingleton<ShokuninDefinitionLoader>();       // DI-resolved: writes/reads share one store instance
        services.TryAddSingleton<StepErrorPolicyEnforcer>();
    }
}
