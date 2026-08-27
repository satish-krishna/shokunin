using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Wraps whatever <see cref="IEntityStore"/> the backend registered, without naming its type.
/// </summary>
/// <remarks>
/// Several tests force a race or a stale read by decorating the entity store. They used to do it by
/// constructing <c>EfEntityStore</c> over a resolved <c>StatechartDbContext</c> directly, which named
/// the Postgres adapter in a test whose subject is provider-agnostic and made the class impossible to
/// run on Mongo. Decorating the existing registration instead keeps the decorator honest -- it wraps
/// the store the host actually uses, on whichever provider, rather than a second one built beside it.
/// </remarks>
internal static class EntityStoreDecoration
{
    public static IServiceCollection DecorateEntityStore(
        this IServiceCollection services, Func<IEntityStore, IServiceProvider, IEntityStore> decorate)
    {
        var registered = services.LastOrDefault(d => d.ServiceType == typeof(IEntityStore))
            ?? throw new InvalidOperationException(
                "No IEntityStore is registered yet. Call the backend's AddPersistence before decorating.");

        services.Remove(registered);
        services.Add(new ServiceDescriptor(
            typeof(IEntityStore), sp => decorate(Inner(sp, registered), sp), registered.Lifetime));
        return services;
    }

    private static IEntityStore Inner(IServiceProvider sp, ServiceDescriptor registered) =>
        registered.ImplementationFactory is not null
            ? (IEntityStore)registered.ImplementationFactory(sp)
            : registered.ImplementationInstance is not null
                ? (IEntityStore)registered.ImplementationInstance
                : (IEntityStore)ActivatorUtilities.CreateInstance(sp, registered.ImplementationType!);
}
