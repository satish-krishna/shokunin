using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shokunin.Modules.Discovery.Domain;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Discovery;

/// <summary>
/// Registers the headless Discovery module services (<see cref="IStepDiscovery"/>,
/// <see cref="ICapabilitiesDiscovery"/>, and <see cref="IWorkflowDiscovery"/>) so both HTTP hosts
/// and in-process headless desktop/CLI hosts can introspect registered steps, built-in shapes,
/// capabilities, and workflows.
/// </summary>
public sealed class DiscoveryModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton<ICodeWorkflowRegistry>(
            new CodeWorkflowRegistry(Array.Empty<CodeWorkflowRegistration>()));

        services.TryAddSingleton<WorkflowDiscoveryMetadataCache>();
        services.TryAddSingleton<IStepDiscovery, StepDiscoveryService>();
        services.TryAddSingleton<ICapabilitiesDiscovery, CapabilitiesDiscoveryService>();
        services.TryAddScoped<IWorkflowDiscovery, WorkflowDiscoveryService>();
    }
}
