using System;
using System.IO;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shokunin.Hosting.AspNetCore;

namespace Shokunin.Studio.AspNetCore;

/// <summary>
/// ASP.NET Core registration and endpoint mapping extensions for hosting the embedded Shokunin
/// Studio Angular UI directly from a Shokunin web host.
/// </summary>
public static class ShokuninStudioExtensions
{
    private const string MappedMarkerKey = "Shokunin.Studio.AspNetCore.Mapped";

    /// <summary>
    /// Registers the embedded Shokunin Studio UI under <paramref name="basePath"/> (default
    /// <c>"/studio"</c>). When <c>app.UseShokuninHost()</c> or <c>app.MapShokuninEndpoints()</c>
    /// runs, Studio is mapped automatically and configured to talk to the host's own API prefix.
    /// </summary>
    public static IShokuninWebBuilder AddShokuninStudio(
        this IShokuninWebBuilder builder,
        string basePath = "/studio",
        Action<ShokuninStudioOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddShokuninStudio(basePath, configure);
        return builder;
    }

    /// <summary>
    /// Registers the embedded Shokunin Studio UI services directly on <paramref name="services"/>
    /// for hosts that call <see cref="MapShokuninStudio"/> explicitly.
    /// </summary>
    public static IServiceCollection AddShokuninStudio(
        this IServiceCollection services,
        string basePath = "/studio",
        Action<ShokuninStudioOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new ShokuninStudioOptions
        {
            BasePath = ShokuninStudioOptions.NormalizeBasePath(basePath),
        };
        configure?.Invoke(options);
        options.BasePath = ShokuninStudioOptions.NormalizeBasePath(options.BasePath);

        services.RemoveAll<ShokuninStudioOptions>();
        services.AddSingleton(options);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IShokuninEndpointContributor, ShokuninStudioEndpointContributor>());

        return services;
    }

    /// <summary>
    /// Maps the embedded Shokunin Studio SPA assets and fallback routes onto <paramref name="app"/>.
    /// Safe to call even if <c>app.UseShokuninHost()</c> already mapped Studio (idempotent).
    /// </summary>
    public static WebApplication MapShokuninStudio(
        this WebApplication app,
        string? basePath = null)
    {
        ArgumentNullException.ThrowIfNull(app);

        var studioOptions = app.Services.GetService<ShokuninStudioOptions>() ?? new ShokuninStudioOptions();
        if (!string.IsNullOrWhiteSpace(basePath))
        {
            studioOptions.BasePath = ShokuninStudioOptions.NormalizeBasePath(basePath);
        }

        var webOptions = app.Services.GetService<ShokuninWebOptions>();
        MapStudioCore(app, studioOptions, webOptions);
        return app;
    }

    internal static void MapStudioCore(
        WebApplication app,
        ShokuninStudioOptions studioOptions,
        ShokuninWebOptions? webOptions)
    {
        var properties = ((IApplicationBuilder)app).Properties;
        if (properties.ContainsKey(MappedMarkerKey))
        {
            return;
        }

        properties[MappedMarkerKey] = true;

        var normalizedBasePath = ShokuninStudioOptions.NormalizeBasePath(studioOptions.BasePath);
        var apiBaseUrl = ShokuninStudioOptions.NormalizeApiBaseUrl(
            studioOptions.ApiBaseUrl,
            webOptions?.RoutePrefix);

        var store = new StudioAssetStore(typeof(ShokuninStudioExtensions).Assembly, studioOptions.PhysicalAssetsPath);
        var bootConfig = new StudioRuntimeBootConfig(
            ApiBaseUrl: apiBaseUrl,
            HostLabel: studioOptions.HostLabel,
            Mode: "standalone",
            BasePath: normalizedBasePath == "/" ? string.Empty : normalizedBasePath);

        var renderedIndexBytes = Encoding.UTF8.GetBytes(store.RenderIndexHtml(normalizedBasePath, bootConfig));

        IResult ServeIndex(HttpContext http)
        {
            http.Response.Headers.CacheControl = "no-cache";
            return Results.Bytes(renderedIndexBytes, "text/html; charset=utf-8");
        }

        IResult ServeAssetOrFallback(HttpContext http, string? assetPath)
        {
            if (normalizedBasePath != "/"
                && string.Equals(http.Request.Path.Value, normalizedBasePath, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Redirect(normalizedBasePath + "/", permanent: false);
            }

            var requested = (assetPath ?? string.Empty).TrimStart('/');
            if (requested.Length == 0 || requested.Equals("index.html", StringComparison.OrdinalIgnoreCase))
            {
                return ServeIndex(http);
            }

            if (store.TryGetAsset(requested, out var openStream, out var contentType, out var isImmutable))
            {
                http.Response.Headers.CacheControl = isImmutable
                    ? "public, max-age=31536000, immutable"
                    : "no-cache";
                return Results.Stream(openStream(), contentType);
            }

            // Missing files with extensions (e.g. .js, .css, .map, .ttf) return 404 rather than HTML.
            if (Path.HasExtension(requested))
            {
                return Results.NotFound();
            }

            return ServeIndex(http);
        }

        RouteHandlerBuilder ApplyPolicy(RouteHandlerBuilder route)
        {
            route.ExcludeFromDescription();
            if (studioOptions.AllowAnonymousStaticAssets)
            {
                route.AllowAnonymous();
            }

            return route;
        }

        var pattern = normalizedBasePath == "/" ? "/{**assetPath}" : normalizedBasePath + "/{**assetPath}";
        ApplyPolicy(app.MapGet(pattern, ServeAssetOrFallback)).WithOrder(int.MaxValue);
    }

    private sealed class ShokuninStudioEndpointContributor(ShokuninStudioOptions options)
        : IShokuninEndpointContributor
    {
        public void Map(WebApplication app, ShokuninWebOptions webOptions)
        {
            MapStudioCore(app, options, webOptions);
        }
    }
}
