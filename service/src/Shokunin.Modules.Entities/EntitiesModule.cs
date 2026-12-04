using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Durable;

namespace Shokunin.Modules.Entities;

/// <summary>
/// This module's own registrations: <see cref="EntityCreator"/>, the domain service behind
/// <c>POST /v1/entities</c>; <see cref="EntityReader"/>, the domain service behind
/// <c>GET /v1/entities/{id}</c> and <c>GET /v1/entities/{id}/transitions</c>; <see
/// cref="EntityLister"/>, the domain service behind <c>GET /v1/entities</c>; <see
/// cref="CommandSubmitter"/>, the domain service behind <c>POST /v1/entities/{id}/commands</c>;
/// <see cref="DeferredCommandDrainer"/>, which drains held commands whenever an entity settles; and
/// <see cref="CommandReader"/>, the domain service behind <c>GET /v1/commands/{id}</c>. The statechart
/// runtime's own services (catalog, dispatcher, entity store) are still registered EXPLICITLY at the
/// composition root, never here.
/// </summary>
public sealed class EntitiesModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<EntityCreator>();
        services.AddScoped<EntityReader>();
        services.AddScoped<EntityLister>();
        services.AddScoped<CommandSubmitter>();
        services.AddScoped<CommandReader>();
        services.AddSingleton<DeferredCommandDrainer>();
        services.AddSingleton<IEntityTransitionObserver>(sp => sp.GetRequiredService<DeferredCommandDrainer>());
    }
}
