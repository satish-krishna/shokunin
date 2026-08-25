using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities;

/// <summary>
/// This module's OWN registrations only. It has none yet: the entity surface's whole runtime is the
/// statechart engine, and that engine is wired EXPLICITLY at the composition root, never here.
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
    }
}
