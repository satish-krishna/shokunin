using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Definition;

namespace Shokunin.Modules.Definitions;

/// <summary>
/// This module's OWN registrations only. Provider persistence — the IDefinitionStore implementation
/// and its ISchemaInitializer — is wired EXPLICITLY at the composition root (ADR-0021), never here and
/// never via an auto-discovered IModule: a process referencing more than one provider's persistence
/// assembly (as the integration test project does) would otherwise wire two backends into one host.
/// </summary>
/// <remarks>ShokuninDefinitionLoader is deliberately NOT registered here. The Workflows module already
/// registers it as a singleton along with the binder registry, schema provider, and error-policy store
/// it depends on, and registering a second one would give this module a loader whose stores are not the
/// ones the workflow host reads from. StatechartLoader is stateless and has no such registration
/// anywhere yet, so this module owns it.</remarks>
internal sealed class DefinitionsModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<StatechartLoader>();
        services.AddScoped<DefinitionPublisher>();
        services.AddScoped<Contracts.IDefinitionCatalog, DefinitionCatalogAdapter>();

        // Scoped, because it sits over the scoped IDefinitionStore. The statechart catalog that
        // consumes it is a singleton, so the composition root reaches it through a scope per call
        // rather than by constructor injection.
        services.AddScoped<IDefinitionTextResolver, CatalogDefinitionTextResolver>();
    }
}
