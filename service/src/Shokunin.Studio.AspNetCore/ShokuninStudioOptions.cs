using System;

namespace Shokunin.Studio.AspNetCore;

/// <summary>
/// Options controlling how the embedded Shokunin Studio SPA is served from an ASP.NET Core host.
/// </summary>
public sealed class ShokuninStudioOptions
{
    /// <summary>
    /// URL base path where Shokunin Studio is mounted (default <c>"/studio"</c>). Pass <c>"/"</c>
    /// to mount Studio at the host root.
    /// </summary>
    public string BasePath { get; set; } = "/studio";

    /// <summary>
    /// Base URL passed to Studio's <c>createShokuninClient</c>. When <see langword="null"/>,
    /// defaults to <see cref="Shokunin.Hosting.AspNetCore.ShokuninWebOptions.RoutePrefix"/>
    /// (empty string for root-mounted <c>/v1/*</c> endpoints, or <c>"/shokunin"</c> when prefixed).
    /// </summary>
    public string? ApiBaseUrl { get; set; }

    /// <summary>
    /// Display label shown in Studio's backend status badge.
    /// </summary>
    public string HostLabel { get; set; } = "Shokunin Host";

    /// <summary>
    /// When <see langword="true"/> (default), marks the static SPA shell and assets under
    /// <see cref="BasePath"/> with <c>AllowAnonymous()</c> so the UI can boot under a default-deny
    /// <c>FallbackPolicy</c> while all <c>/v1/*</c> API endpoints remain strictly authenticated.
    /// </summary>
    public bool AllowAnonymousStaticAssets { get; set; } = true;

    /// <summary>
    /// Optional physical directory override containing built Studio files (<c>index.html</c>, JS,
    /// CSS) instead of the assembly's embedded resources. Useful during local UI development or tests.
    /// </summary>
    public string? PhysicalAssetsPath { get; set; }

    internal static string NormalizeBasePath(string? basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return "/studio";
        }

        var trimmed = basePath.Trim().Trim('/');
        return trimmed.Length == 0 ? "/" : "/" + trimmed;
    }

    internal static string NormalizeApiBaseUrl(string? apiBaseUrl, string? routePrefix)
    {
        var raw = apiBaseUrl ?? routePrefix;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.TrimEnd('/');
        }

        var path = trimmed.Trim('/');
        return path.Length == 0 ? string.Empty : "/" + path;
    }
}
