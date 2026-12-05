using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Shokunin.Modules.Definitions.Transport;
using Shokunin.Modules.Discovery.Transport;
using Shokunin.Modules.Entities.Transport;
using Shokunin.Modules.Workflows.Transport;

namespace Shokunin.Hosting.AspNetCore;

/// <summary>
/// Options controlling how Shokunin mounts into an ASP.NET Core <see cref="WebApplication"/> —
/// either as a dedicated host (default) or embedded inside an existing web application.
/// </summary>
public sealed class ShokuninWebOptions
{
    /// <summary>
    /// When <see langword="true"/> (default), sets ASP.NET Core's global <c>FallbackPolicy</c> to
    /// default-deny (requiring an authenticated user except on <see cref="ApiDocsPathPrefixes"/>).
    /// Set to <see langword="false"/> when embedding Shokunin into an existing web app that owns its
    /// own fallback policy; Shokunin endpoints still enforce their explicit <c>Policies(Scopes.*)</c>.
    /// </summary>
    public bool ConfigureFallbackPolicy { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), registers <c>ProblemDetails</c> and
    /// <c>FallbackExceptionHandler</c> and enables <c>UseExceptionHandler()</c> in
    /// <c>UseShokuninHost()</c>. Set to <see langword="false"/> when the parent web app owns global
    /// exception handling.
    /// </summary>
    public bool UseShokuninExceptionHandler { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), Shokunin calls <c>AddFastEndpoints</c> and
    /// <c>UseFastEndpoints</c>. Set to <see langword="false"/> when embedding inside an existing
    /// FastEndpoints application that registers <c>AddFastEndpoints</c> itself (include
    /// <see cref="ShokuninWebHost.DefaultEndpointAssemblies"/> in the parent app's assemblies).
    /// </summary>
    public bool ConfigureFastEndpoints { get; set; } = true;

    /// <summary>
    /// Optional FastEndpoints global route prefix (for example <c>"shokunin"</c> to serve routes at
    /// <c>/shokunin/v1/...</c>). Null by default (<c>/v1/...</c>).
    /// </summary>
    public string? RoutePrefix { get; set; }

    /// <summary>
    /// When <see langword="true"/> (default), registers and maps OpenAPI (<c>/openapi/v1.json</c>)
    /// and Scalar UI (<c>/scalar</c>). Set to <see langword="false"/> for embedded web apps or
    /// headless desktop sidecars that do not expose API docs.
    /// </summary>
    public bool MapApiDocs { get; set; } = true;

    public string OpenApiTitle { get; set; } = "Shokunin API";

    public string OpenApiVersion { get; set; } = "v1";

    public string OpenApiDocumentName { get; set; } = "v1";

    /// <summary>
    /// Path prefixes exempted from the default-deny <c>FallbackPolicy</c> so OpenAPI/Scalar remain
    /// readable by codegen and developer tooling.
    /// </summary>
    public IReadOnlyList<PathString> ApiDocsPathPrefixes { get; set; } =
    [
        new PathString("/openapi"),
        new PathString("/scalar"),
    ];

    /// <summary>
    /// When <see langword="true"/> (default), registers a <c>"self"</c> liveness check and maps
    /// <see cref="HealthCheckPath"/> with <c>AllowAnonymous()</c>.
    /// </summary>
    public bool MapHealthChecks { get; set; } = true;

    public string HealthCheckPath { get; set; } = "/health/live";

    /// <summary>
    /// Applies safe defaults for embedding Shokunin inside an existing ASP.NET Core application:
    /// disables global <c>FallbackPolicy</c>, global exception handler takeover, API docs, and
    /// health check mapping while keeping Shokunin's own scope authorization policies active.
    /// </summary>
    public ShokuninWebOptions ConfigureForEmbeddedApp(string? routePrefix = null)
    {
        ConfigureFallbackPolicy = false;
        UseShokuninExceptionHandler = false;
        MapApiDocs = false;
        MapHealthChecks = false;
        RoutePrefix = routePrefix;
        return this;
    }

    internal bool IsApiDocsPath(PathString path)
    {
        foreach (var prefix in ApiDocsPathPrefixes)
        {
            if (path.StartsWithSegments(prefix))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Hook run when Shokunin configures the <see cref="WebApplication"/> pipeline (used by auth
/// providers such as <c>Shokunin.Auth.LocalToken</c> to verify bound addresses without coupling
/// <c>Shokunin.Hosting.AspNetCore</c> to any specific auth provider).
/// </summary>
public interface IShokuninPipelineValidator
{
    void Validate(WebApplication app);
}

/// <summary>
/// Hook run when Shokunin maps endpoints onto a <see cref="WebApplication"/> (used by optional
/// packages such as <c>Shokunin.Studio.AspNetCore</c> to mount additional endpoints without
/// coupling <c>Shokunin.Hosting.AspNetCore</c> to UI assets).
/// </summary>
public interface IShokuninEndpointContributor
{
    void Map(WebApplication app, ShokuninWebOptions options);
}

/// <summary>
/// Fluent builder for composing an ASP.NET Core Shokunin host (dedicated service, loopback desktop
/// sidecar, or embedded inside an existing web app).
/// </summary>
public interface IShokuninWebBuilder : IShokuninBuilder
{
    IHostEnvironment Environment { get; }

    IWebHostBuilder WebHost { get; }

    ShokuninWebOptions WebOptions { get; }

    IShokuninWebBuilder ConfigureWeb(Action<ShokuninWebOptions> configure);

    IShokuninWebBuilder AddEndpointAssembly(Assembly assembly);
}

/// <summary>
/// Explicit endpoint assembly list for consumers embedding Shokunin inside an existing
/// FastEndpoints-based ASP.NET Core application.
/// </summary>
public static class ShokuninWebHost
{
    public static IReadOnlyList<Assembly> DefaultEndpointAssemblies { get; } =
    [
        DefinitionsHttpEndpoints.Assembly,
        DiscoveryHttpEndpoints.Assembly,
        EntitiesHttpEndpoints.Assembly,
        WorkflowsHttpEndpoints.Assembly,
    ];
}
