using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities;

/// <summary>
/// This module's own registrations: <see cref="EntityCreator"/>, the domain service behind
/// <c>POST /v1/entities</c>, and <see cref="EntityReader"/>, the domain service behind
/// <c>GET /v1/entities/{id}</c> and <c>GET /v1/entities/{id}/transitions</c>. The statechart runtime
/// itself (catalog, dispatcher, entity store) is still wired EXPLICITLY at the composition root,
/// never here.
/// </summary>
/// <remarks>
/// The reason is the reason provider persistence is wired there (ADR-0021): module registrations are
/// auto-discovered by enumerating every "Shokunin.Modules.*" assembly in the process's
/// DependencyContext, and auto-discovery is exactly what lets a process referencing two providers'
/// assemblies wire two of something into one host. The statechart runtime binds to whichever
/// IEntityStore, IEntityLock, and workflow-core persistence provider the selected branch registered,
/// so it belongs on that same reviewed branch rather than in a module that cannot see the selection.
/// The type exists so ModuleDiscovery has a registration seam here the day this module grows one.
/// </remarks>
internal sealed class EntitiesModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<EntityCreator>();
        services.AddScoped<EntityReader>();
    }
}
