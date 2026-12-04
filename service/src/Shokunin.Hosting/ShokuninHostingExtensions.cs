using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shokunin.Persistence.Abstractions;
using Shokunin.SharedKernel;

namespace Shokunin.Hosting;

/// <summary>
/// Service-provider factory decorator enforcing both ADR-0021 single-persistence-provider validation
/// and fail-fast authentication/identity provider validation at <c>Build()</c>.
/// </summary>
public sealed class ValidatingShokuninServiceProviderFactory : IServiceProviderFactory<IServiceCollection>
{
    private readonly ValidatingPersistenceServiceProviderFactory _inner;
    private readonly bool _requireHttpAuth;

    public ValidatingShokuninServiceProviderFactory(
        IServiceProviderFactory<IServiceCollection> inner,
        bool requireHttpAuth = false)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = new ValidatingPersistenceServiceProviderFactory(inner, requireProvider: true);
        _requireHttpAuth = requireHttpAuth;
    }

    public IServiceCollection CreateBuilder(IServiceCollection services) => _inner.CreateBuilder(services);

    public IServiceProvider CreateServiceProvider(IServiceCollection containerBuilder)
    {
        containerBuilder.ValidateShokuninRegistrations(_requireHttpAuth);
        return _inner.CreateServiceProvider(containerBuilder);
    }
}

/// <summary>
/// Entry points for composing and bootstrapping a headless Shokunin host on <see cref="IHostApplicationBuilder"/>,
/// <see cref="IServiceCollection"/>, and <see cref="IHost"/>.
/// </summary>
public static class ShokuninHostingExtensions
{
    /// <summary>
    /// Adds a headless Shokunin host (engine, Definitions catalog, Entities/Commands, statechart runtime,
    /// and startup lifecycle) to <paramref name="builder"/>. Use the callback to select exactly one
    /// persistence provider, one identity/auth provider (such as <see cref="UseInProcessUser(IShokuninBuilder, string, IEnumerable{string}?)"/>),
    /// and any custom workflow steps.
    /// </summary>
    public static IHostApplicationBuilder AddShokunin(
        this IHostApplicationBuilder builder,
        Action<IShokuninBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var shokunin = new ShokuninBuilder(builder.Services, builder.Configuration);
        configure(shokunin);
        shokunin.FinalizeCoreRegistrations();

        if (shokunin.RuntimeOptions.UseValidatingServiceProviderFactory)
        {
            builder.ConfigureContainer(
                new ValidatingShokuninServiceProviderFactory(
                    new DefaultServiceProviderFactory(new ServiceProviderOptions
                    {
                        ValidateScopes = true,
                        ValidateOnBuild = true,
                    }),
                    requireHttpAuth: false));
        }

        return builder;
    }

    /// <summary>
    /// Adds headless Shokunin services directly to an <see cref="IServiceCollection"/> when hosting
    /// outside <see cref="IHostApplicationBuilder"/>. Call <see cref="ValidateShokuninRegistrations"/>
    /// before building the service provider.
    /// </summary>
    public static IServiceCollection AddShokunin(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<IShokuninBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configure);

        var shokunin = new ShokuninBuilder(services, configuration);
        configure(shokunin);
        shokunin.FinalizeCoreRegistrations();
        return services;
    }

    /// <summary>
    /// Configures an in-process identity for single-user headless desktop, CLI, or worker apps
    /// without an HTTP server. Rejected at build time if used on an ASP.NET Core HTTP host.
    /// </summary>
    public static IShokuninBuilder UseInProcessUser(
        this IShokuninBuilder builder,
        string actor = "user:local",
        IEnumerable<string>? scopes = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseInProcessUser(new InProcessCurrentUser(actor, scopes));
    }

    /// <summary>
    /// Configures a custom in-process <see cref="ICurrentUser"/> implementation for headless apps
    /// without an HTTP server. Rejected at build time if used on an ASP.NET Core HTTP host.
    /// </summary>
    public static IShokuninBuilder UseInProcessUser(
        this IShokuninBuilder builder,
        ICurrentUser currentUser)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(currentUser);

        builder.RegisterAuthProvider(ShokuninAuthKind.InProcess, "InProcess");
        builder.Services.AddSingleton(currentUser);
        return builder;
    }

    /// <summary>
    /// Validates both persistence provider registrations (ADR-0021) and auth/identity provider
    /// registrations (fail-fast default-deny) prior to building the DI container.
    /// </summary>
    public static IServiceCollection ValidateShokuninRegistrations(
        this IServiceCollection services,
        bool requireHttpAuth = false)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.ValidatePersistenceRegistrations(requireProvider: true);

        var authRegistrations = services
            .Where(d => d.ServiceType == typeof(ShokuninAuthRegistration))
            .Select(d => d.ImplementationInstance as ShokuninAuthRegistration)
            .Where(r => r is not null)
            .ToList();

        if (authRegistrations.Count == 0)
        {
            throw new InvalidOperationException(
                "No Shokunin authentication or identity provider is registered. "
                + (requireHttpAuth
                    ? "Configure an HTTP auth provider (for example UseJwtAuth, UseLocalTokenAuth, or UseCustomAuth) before building the host."
                    : "Configure an identity provider (for example UseInProcessUser, UseJwtAuth, UseLocalTokenAuth, or UseCustomAuth) before building the host."));
        }

        if (authRegistrations.Count > 1)
        {
            var names = string.Join(", ", authRegistrations.Select(r => r!.ProviderName));
            throw new InvalidOperationException(
                $"Multiple Shokunin authentication/identity providers are registered ({names}). Register exactly one per host.");
        }

        if (requireHttpAuth && authRegistrations[0]!.Kind == ShokuninAuthKind.InProcess)
        {
            throw new InvalidOperationException(
                "UseInProcessUser is only permitted for headless hosts without HTTP endpoints. "
                + "For HTTP hosts (including desktop loopback sidecars), configure UseLocalTokenAuth, UseJwtAuth, or UseCustomAuth.");
        }

        return services;
    }

    /// <summary>
    /// Runs every registered <see cref="ISchemaInitializer"/> through the selected provider's
    /// <see cref="ISchemaBootstrapCoordinator"/>. Call after <c>Build()</c> and before <c>Run()</c>/<c>StartAsync()</c>.
    /// </summary>
    public static Task InitializeShokuninSchemaAsync(
        this IHost host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Services.InitializeShokuninSchemaAsync(cancellationToken);
    }

    /// <summary>
    /// Runs every registered <see cref="ISchemaInitializer"/> through the selected provider's
    /// <see cref="ISchemaBootstrapCoordinator"/>.
    /// </summary>
    public static Task InitializeShokuninSchemaAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        var coordinator = services.GetRequiredService<ISchemaBootstrapCoordinator>();
        return coordinator.ExecuteAsync(
            async ct =>
            {
                using var scope = services.CreateScope();
                foreach (var initializer in scope.ServiceProvider.GetServices<ISchemaInitializer>())
                {
                    await initializer.Initialize(ct);
                }
            },
            cancellationToken);
    }
}
