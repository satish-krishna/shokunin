using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities;

/// <summary>
/// This module's own registrations: <see cref="EntityCreator"/>, the domain service behind
/// <c>POST /v1/entities</c>; <see cref="EntityReader"/>, the domain service behind
/// <c>GET /v1/entities/{id}</c> and <c>GET /v1/entities/{id}/transitions</c>; <see
/// cref="EntityLister"/>, the domain service behind <c>GET /v1/entities</c>; <see
/// cref="CommandSubmitter"/>, the domain service behind <c>POST /v1/entities/{id}/commands</c>; and
/// <see cref="CommandReader"/>, the domain service behind <c>GET /v1/commands/{id}</c>. The statechart
/// runtime's own services (catalog, dispatcher, entity store) are still registered EXPLICITLY at the
/// composition root, never here.
/// </summary>
/// <remarks>
/// <para>
/// The reason is the reason provider persistence is wired there (ADR-0021): module registrations are
/// auto-discovered by enumerating every "Shokunin.Modules.*" assembly in the process's
/// DependencyContext, and auto-discovery is exactly what lets a process referencing two providers'
/// assemblies wire two of something into one host. The statechart runtime's services bind to whichever
/// IEntityStore, IEntityLock, and workflow-core persistence provider the selected branch registered,
/// so they belong on that same reviewed branch rather than in a module that cannot see the selection.
/// The type exists so ModuleDiscovery has a registration seam here the day this module grows one.
/// </para>
/// <para>
/// That claim is about the runtime's SERVICES only, and the distinction matters. Its LIFECYCLE --
/// registering TransitionWorkflow and the two escalation workflows, calling
/// ActivityLifecycleSubscriber.Subscribe(), starting ActivitySweep -- does live in an auto-discovered
/// module, Shokunin.Modules.Workflows, because all three hang off workflow-core's own host start and
/// stop, which that module's IHostedService owns. So a host composed without the Workflows module
/// registers the statechart services and never starts them: no transition workflow in the registry, no
/// activity outcome routed back, no sweep. Recorded in ROADMAP.md as a structural wrinkle for a later
/// slice; see HostComposition.AddStatechartRuntime for the same note at the registration site.
/// </para>
/// </remarks>
internal sealed class EntitiesModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<EntityCreator>();
        services.AddScoped<EntityReader>();
        services.AddScoped<EntityLister>();
        services.AddScoped<CommandSubmitter>();
        services.AddScoped<CommandReader>();
    }
}
