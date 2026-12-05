using Microsoft.Extensions.DependencyInjection;

namespace Shokunin.Persistence.Abstractions;

/// <summary>
/// Canonical provider names used by <see cref="PersistenceServiceCollectionExtensions.EnsureSinglePersistenceProvider"/>
/// to enforce ADR-0021's one-store-per-instance invariant across engine, module, and locking registrations.
/// </summary>
public static class PersistenceProviderNames
{
    public const string Postgres = "Postgres";
    public const string Mongo = "Mongo";
    public const string FileSystem = "FileSystem";
    public const string Sqlite = "Sqlite";

    /// <summary>
    /// Known provider tokens that appear as the trailing segment of Shokunin persistence and locking
    /// assembly names (e.g. <c>Shokunin.Persistence.Mongo</c>, <c>Shokunin.Locking.Postgres</c>).
    /// </summary>
    internal static readonly string[] KnownProviders = [Postgres, Mongo, FileSystem, Sqlite];

    /// <summary>
    /// Providers backed by the shared <c>Shokunin.Persistence.EntityFramework</c> relational base.
    /// </summary>
    internal static readonly string[] EntityFrameworkProviders = [Postgres, Sqlite];
}

/// <summary>
/// Marker singleton placed in <see cref="IServiceCollection"/> by the first persistence or locking
/// registration so any subsequent registration from a different provider fails immediately.
/// </summary>
public sealed record PersistenceProviderRegistration(string ProviderName);

/// <summary>
/// Marker singleton recording a single-instance Shokunin persistence or lock port (such as
/// <c>IEntityStore</c>, <c>IDefinitionStore</c>, or <c>IEntityLock</c>) so build-time validation
/// can reject duplicate or cross-provider registrations without this assembly referencing engine or
/// service assemblies (ADR-0001).
/// </summary>
public sealed record SingleInstancePersistencePort(Type ServiceType);

/// <summary>
/// Registration-time and build-time enforcement of ADR-0021's one-store-per-instance invariant on
/// <see cref="IServiceCollection"/>.
/// </summary>
public static class PersistenceServiceCollectionExtensions
{
    /// <summary>
    /// Records <paramref name="providerName"/> as the single persistence provider on
    /// <paramref name="services"/> and tracks any <paramref name="singleInstancePorts"/> this
    /// registration owns. Throws <see cref="InvalidOperationException"/> immediately if a different
    /// provider was already registered on <paramref name="services"/>.
    /// </summary>
    public static IServiceCollection EnsureSinglePersistenceProvider(
        this IServiceCollection services,
        string providerName,
        params Type[] singleInstancePorts)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (string.IsNullOrWhiteSpace(providerName))
        {
            throw new ArgumentException("Persistence provider name is required.", nameof(providerName));
        }

        var existingProviders = ReadRegisteredProviders(services);
        foreach (var existing in existingProviders)
        {
            if (!string.Equals(existing, providerName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Cannot register persistence provider '{providerName}': '{existing}' is already registered on this IServiceCollection. " +
                    "Shokunin supports only one persistence provider per host instance (ADR-0021).");
            }
        }

        if (existingProviders.Count == 0)
        {
            services.AddSingleton(new PersistenceProviderRegistration(providerName));
        }

        var trackedPorts = ReadTrackedPorts(services);
        foreach (var port in singleInstancePorts)
        {
            ArgumentNullException.ThrowIfNull(port);
            if (trackedPorts.Add(port))
            {
                services.AddSingleton(new SingleInstancePersistencePort(port));
            }
        }

        return services;
    }

    /// <summary>
    /// Validates <paramref name="services"/> prior to building an <see cref="IServiceProvider"/>:
    /// verifies at most one (or, when <paramref name="requireProvider"/> is <see langword="true"/>,
    /// exactly one) persistence provider is registered, rejects duplicate registrations for any
    /// tracked single-instance store/lock port, and rejects manual registrations whose
    /// implementation assembly belongs to a conflicting Shokunin provider.
    /// </summary>
    public static IServiceCollection ValidatePersistenceRegistrations(
        this IServiceCollection services,
        bool requireProvider = false,
        params Type[] additionalSingleInstancePorts)
    {
        ArgumentNullException.ThrowIfNull(services);

        var providers = ReadRegisteredProviders(services);
        if (requireProvider && providers.Count == 0)
        {
            throw new InvalidOperationException(
                "No persistence provider is registered on this IServiceCollection. " +
                "Register exactly one provider (for example AddPostgresPersistence, AddMongoPersistence, AddFileSystemPersistence, or AddSqlitePersistence).");
        }

        if (providers.Count > 1)
        {
            var joined = string.Join(", ", providers.OrderBy(p => p, StringComparer.Ordinal));
            throw new InvalidOperationException(
                $"Multiple persistence providers are registered on this IServiceCollection ({joined}). " +
                "Shokunin supports only one persistence provider per host instance (ADR-0021).");
        }

        var activeProvider = providers.Count == 1 ? providers.First() : null;

        var ports = ReadTrackedPorts(services);
        foreach (var extraPort in additionalSingleInstancePorts)
        {
            ArgumentNullException.ThrowIfNull(extraPort);
            ports.Add(extraPort);
        }

        foreach (var port in ports)
        {
            var registrations = services.Where(d => d.ServiceType == port).ToList();
            if (registrations.Count > 1)
            {
                var names = string.Join(", ", registrations.Select(DescribeImplementation));
                throw new InvalidOperationException(
                    $"Multiple registrations detected for single-instance persistence port '{port.Name}' ({names}). " +
                    "Shokunin supports only one persistence provider per host instance (ADR-0021).");
            }

            if (activeProvider is not null && registrations.Count == 1)
            {
                var implType = registrations[0].ImplementationType
                    ?? registrations[0].ImplementationInstance?.GetType();

                if (implType is not null
                    && TryGetConflictingProvider(implType.Assembly.GetName().Name, activeProvider, out var implProvider))
                {
                    throw new InvalidOperationException(
                        $"Persistence port '{port.Name}' is registered to '{implType.FullName}' (provider '{implProvider}'), " +
                        $"which conflicts with the active persistence provider '{activeProvider}' (ADR-0021).");
                }
            }
        }

        return services;
    }

    private static HashSet<string> ReadRegisteredProviders(IServiceCollection services)
    {
        var providers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType != typeof(PersistenceProviderRegistration))
            {
                continue;
            }

            if (descriptor.ImplementationInstance is not PersistenceProviderRegistration marker
                || string.IsNullOrWhiteSpace(marker.ProviderName))
            {
                throw new InvalidOperationException(
                    "PersistenceProviderRegistration must be registered as a singleton instance with a non-empty ProviderName.");
            }

            providers.Add(marker.ProviderName);
        }

        return providers;
    }

    private static HashSet<Type> ReadTrackedPorts(IServiceCollection services)
    {
        var ports = new HashSet<Type>();

        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(SingleInstancePersistencePort)
                && descriptor.ImplementationInstance is SingleInstancePersistencePort marker)
            {
                ports.Add(marker.ServiceType);
            }
        }

        return ports;
    }

    private static string DescribeImplementation(ServiceDescriptor descriptor) =>
        descriptor.ImplementationType?.FullName
        ?? descriptor.ImplementationInstance?.GetType().FullName
        ?? descriptor.ImplementationFactory?.Method.DeclaringType?.FullName
        ?? "factory";

    private static bool TryGetConflictingProvider(string? assemblyName, string activeProvider, out string provider)
    {
        provider = string.Empty;
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return false;
        }

        if (!assemblyName.Contains(".Persistence.", StringComparison.Ordinal)
            && !assemblyName.Contains(".Locking.", StringComparison.Ordinal))
        {
            return false;
        }

        // EntityFramework is the shared relational base backing EF-based providers (Postgres, Sqlite).
        if (assemblyName.EndsWith(".EntityFramework", StringComparison.Ordinal))
        {
            if (PersistenceProviderNames.EntityFrameworkProviders.Contains(activeProvider, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            provider = "EntityFramework";
            return true;
        }

        foreach (var known in PersistenceProviderNames.KnownProviders)
        {
            if (assemblyName.EndsWith("." + known, StringComparison.Ordinal))
            {
                if (string.Equals(known, activeProvider, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                provider = known;
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// An <see cref="IServiceProviderFactory{TContainerBuilder}"/> decorator that runs
/// <see cref="PersistenceServiceCollectionExtensions.ValidatePersistenceRegistrations"/> immediately
/// before the underlying <see cref="IServiceProvider"/> is built, ensuring one-store violations fail
/// at <c>Build()</c> time even if services were added after composition-root setup.
/// </summary>
public sealed class ValidatingPersistenceServiceProviderFactory : IServiceProviderFactory<IServiceCollection>
{
    private readonly IServiceProviderFactory<IServiceCollection> _inner;
    private readonly bool _requireProvider;
    private readonly Type[] _additionalSingleInstancePorts;

    public ValidatingPersistenceServiceProviderFactory(
        IServiceProviderFactory<IServiceCollection> inner,
        bool requireProvider = false,
        params Type[] additionalSingleInstancePorts)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _requireProvider = requireProvider;
        _additionalSingleInstancePorts = additionalSingleInstancePorts ?? [];
    }

    public IServiceCollection CreateBuilder(IServiceCollection services) => _inner.CreateBuilder(services);

    public IServiceProvider CreateServiceProvider(IServiceCollection containerBuilder)
    {
        containerBuilder.ValidatePersistenceRegistrations(_requireProvider, _additionalSingleInstancePorts);
        return _inner.CreateServiceProvider(containerBuilder);
    }
}
