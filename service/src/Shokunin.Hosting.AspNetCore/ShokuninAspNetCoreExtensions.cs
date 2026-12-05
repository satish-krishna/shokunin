using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using FastEndpoints;
using FastEndpoints.OpenApi;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Scalar.AspNetCore;
using Shokunin.Hosting.AspNetCore.Security;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Hosting.AspNetCore;

internal sealed class ShokuninWebBuilder : ShokuninBuilder, IShokuninWebBuilder
{
    private readonly List<Assembly> _endpointAssemblies = [.. ShokuninWebHost.DefaultEndpointAssemblies];

    public ShokuninWebBuilder(WebApplicationBuilder builder)
        : base(builder.Services, builder.Configuration)
    {
        Environment = builder.Environment;
        WebHost = builder.WebHost;
    }

    public IHostEnvironment Environment { get; }

    public IWebHostBuilder WebHost { get; }

    public ShokuninWebOptions WebOptions { get; } = new();

    public IShokuninWebBuilder ConfigureWeb(Action<ShokuninWebOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(WebOptions);
        return this;
    }

    public IShokuninWebBuilder AddEndpointAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (!_endpointAssemblies.Contains(assembly))
        {
            _endpointAssemblies.Add(assembly);
        }

        return this;
    }

    public void FinalizeWebRegistrations()
    {
        FinalizeCoreRegistrations();

        Services.AddSingleton(WebOptions);
        Services.AddHttpContextAccessor();

        var concreteEndpointAssemblies = _endpointAssemblies
            .Distinct()
            .Where(a => a.GetTypes().Any(t =>
                typeof(IEndpoint).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false }))
            .ToArray();

        Services.AddSingleton(new RegisteredEndpointAssemblies(concreteEndpointAssemblies));

        if (WebOptions.ConfigureFastEndpoints && concreteEndpointAssemblies.Length > 0)
        {
            var fastEndpoints = Services.AddFastEndpoints(o =>
            {
                o.DisableAutoDiscovery = true;
                o.Assemblies = concreteEndpointAssemblies;
            });

            if (WebOptions.MapApiDocs)
            {
                fastEndpoints.OpenApiDocument(o =>
                {
                    o.Title = WebOptions.OpenApiTitle;
                    o.Version = WebOptions.OpenApiVersion;
                    o.DocumentName = WebOptions.OpenApiDocumentName;
                    // Emit OpenAPI 3.0.x (nullable: true) rather than 3.1 (type: ["string", "null"])
                    // because @openapi-codegen/typescript 11.x maps 3.1 type arrays to `void`.
                    o.ConfigureOpenApi = oa =>
                        oa.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_0;
                });
            }
        }

        Services.AddAuthorization(options =>
        {
            if (WebOptions.ConfigureFallbackPolicy)
            {
                options.FallbackPolicy = new AuthorizationPolicyBuilder()
                    .AddRequirements(new AuthenticatedOrApiDocsRequirement())
                    .Build();
            }

            foreach (var scope in Scopes.All)
            {
                options.AddPolicy(scope, policy => policy.Requirements.Add(new ScopeRequirement(scope)));
            }
        });

        Services.AddScoped<IAuthorizationHandler, ScopeHandler>();
        if (WebOptions.ConfigureFallbackPolicy)
        {
            Services.AddSingleton<IAuthorizationHandler, AuthenticatedOrApiDocsHandler>();
        }

        if (WebOptions.MapHealthChecks)
        {
            Services.AddHealthChecks()
                .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);
        }

        if (WebOptions.UseShokuninExceptionHandler)
        {
            Services.AddProblemDetails();
            Services.AddExceptionHandler<FallbackExceptionHandler>();
        }
    }
}

internal sealed record RegisteredEndpointAssemblies(Assembly[] Assemblies);

/// <summary>
/// ASP.NET Core composition and middleware extensions for dedicated and embedded Shokunin hosts.
/// </summary>
public static class ShokuninAspNetCoreExtensions
{
    /// <summary>
    /// Adds Shokunin services and HTTP endpoints to <paramref name="builder"/>. Select exactly one
    /// persistence provider and one HTTP authentication provider inside <paramref name="configure"/>.
    /// </summary>
    public static WebApplicationBuilder AddShokuninWeb(
        this WebApplicationBuilder builder,
        Action<IShokuninWebBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var shokunin = new ShokuninWebBuilder(builder);
        configure(shokunin);
        shokunin.FinalizeWebRegistrations();

        if (shokunin.RuntimeOptions.UseValidatingServiceProviderFactory)
        {
            builder.Host.UseServiceProviderFactory(
                new ValidatingShokuninServiceProviderFactory(
                    new DefaultServiceProviderFactory(new ServiceProviderOptions
                    {
                        ValidateScopes = true,
                        ValidateOnBuild = true,
                    }),
                    requireHttpAuth: true));
        }

        return builder;
    }

    /// <summary>
    /// Wires custom/bring-your-own ASP.NET Core authentication for embedding Shokunin into an
    /// existing web application that already configures <c>AddAuthentication(...)</c>. Shokunin's
    /// six scope policies evaluate against <typeparamref name="TCurrentUser"/>.
    /// </summary>
    public static IShokuninWebBuilder UseCustomAuth<TCurrentUser>(this IShokuninWebBuilder builder)
        where TCurrentUser : class, ICurrentUser
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.RegisterAuthProvider(ShokuninAuthKind.HttpCustom, typeof(TCurrentUser).Name);
        builder.Services.AddScoped<ICurrentUser, TCurrentUser>();
        return builder;
    }

    /// <summary>
    /// Wires custom/bring-your-own ASP.NET Core authentication using a scoped <see cref="ICurrentUser"/>
    /// factory delegate.
    /// </summary>
    public static IShokuninWebBuilder UseCustomAuth(
        this IShokuninWebBuilder builder,
        Func<IServiceProvider, ICurrentUser> currentUserFactory,
        string providerName = "CustomHttp")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(currentUserFactory);

        builder.RegisterAuthProvider(ShokuninAuthKind.HttpCustom, providerName);
        builder.Services.AddScoped(currentUserFactory);
        return builder;
    }

    /// <summary>
    /// Configures the complete HTTP middleware and endpoint pipeline for a dedicated Shokunin host
    /// (standalone web service or desktop loopback sidecar): runs pipeline validators, exception
    /// handler, authentication, authorization, FastEndpoints, optional OpenAPI/Scalar, and liveness.
    /// </summary>
    public static WebApplication UseShokuninHost(
        this WebApplication app,
        Action<ShokuninWebOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(app);

        var options = app.Services.GetRequiredService<ShokuninWebOptions>();
        configure?.Invoke(options);

        RunPipelineValidators(app);

        if (options.UseShokuninExceptionHandler)
        {
            app.UseExceptionHandler();
        }

        app.UseAuthentication();
        app.UseAuthorization();

        MapShokuninEndpointsCore(app, options);
        return app;
    }

    /// <summary>
    /// Maps only Shokunin's endpoints (and optional docs/health checks) into an existing ASP.NET Core
    /// application that has already configured its own exception handling, <c>UseAuthentication()</c>,
    /// and <c>UseAuthorization()</c>.
    /// </summary>
    public static WebApplication MapShokuninEndpoints(
        this WebApplication app,
        Action<ShokuninWebOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(app);

        var options = app.Services.GetRequiredService<ShokuninWebOptions>();
        configure?.Invoke(options);

        RunPipelineValidators(app);
        MapShokuninEndpointsCore(app, options);
        return app;
    }

    private static void RunPipelineValidators(WebApplication app)
    {
        foreach (var validator in app.Services.GetServices<IShokuninPipelineValidator>())
        {
            validator.Validate(app);
        }
    }

    private static void MapShokuninEndpointsCore(WebApplication app, ShokuninWebOptions options)
    {
        var endpointAssemblies = app.Services.GetRequiredService<RegisteredEndpointAssemblies>();
        if (options.ConfigureFastEndpoints && endpointAssemblies.Assemblies.Length > 0)
        {
            static void ConfigureFastEndpointsOptions(Config c)
            {
                c.Errors.UseProblemDetails();
                c.Serializer.Options.Converters.Add(
                    new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
            }

            if (!string.IsNullOrWhiteSpace(options.RoutePrefix))
            {
                var prefix = "/" + options.RoutePrefix.Trim('/');
                app.Map(prefix, branch =>
                {
                    branch.UseRouting();
                    branch.UseAuthentication();
                    branch.UseAuthorization();
                    branch.UseEndpoints(endpoints => endpoints.MapFastEndpoints(ConfigureFastEndpointsOptions));
                });
            }
            else
            {
                app.UseFastEndpoints(ConfigureFastEndpointsOptions);
            }

            if (options.MapApiDocs)
            {
                app.MapOpenApi();
                app.MapScalarApiReference(o =>
                    o.WithOpenApiRoutePattern($"/openapi/{options.OpenApiDocumentName}.json"));
            }
        }

        if (options.MapHealthChecks)
        {
            app.MapHealthChecks(
                    options.HealthCheckPath,
                    new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") })
                .AllowAnonymous();
        }

        foreach (var contributor in app.Services.GetServices<IShokuninEndpointContributor>())
        {
            contributor.Map(app, options);
        }
    }
}
