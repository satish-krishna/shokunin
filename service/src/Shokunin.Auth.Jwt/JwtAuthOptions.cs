using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Shokunin.SharedKernel;

namespace Shokunin.Auth.Jwt;

/// <summary>
/// Options for JWT / OIDC bearer-token authentication on a Shokunin HTTP host.
/// </summary>
public sealed class JwtAuthOptions
{
    /// <summary>Required OIDC issuer / authority URL (for example a Keycloak realm URL).</summary>
    public string Authority { get; set; } = string.Empty;

    /// <summary>
    /// Required expected token audience (<c>aud</c> claim). Never defaulted to <c>"account"</c>
    /// because generic Keycloak realm audiences accept tokens minted for unrelated clients.
    /// </summary>
    public string Audience { get; set; } = string.Empty;

    /// <summary>
    /// Overrides <see cref="JwtBearerOptions.RequireHttpsMetadata"/>. When <see langword="null"/>
    /// (default), requires HTTPS everywhere except <c>Development</c>.
    /// </summary>
    public bool? RequireHttpsMetadata { get; set; }

    /// <summary>
    /// Maps an authenticated <see cref="ClaimsPrincipal"/> to <see cref="ICurrentUser.Actor"/>.
    /// Defaults to Keycloak conventions: <c>svc:{client_id}</c>, then <c>user:{preferred_username}</c>,
    /// then <c>user:{sub}</c>. Override for Entra ID, Auth0, Cognito, or custom claim layouts.
    /// </summary>
    public Func<ClaimsPrincipal, string?> ResolveActor { get; set; } = DefaultResolveActor;

    /// <summary>
    /// Maps an authenticated <see cref="ClaimsPrincipal"/> to the granted Shokunin scope set.
    /// Defaults to splitting the space-delimited <c>"scope"</c> claim (plus any repeated <c>"scope"</c>
    /// or <c>"scp"</c> claims). Override for providers that emit scopes under <c>"permissions"</c>
    /// or custom role claims.
    /// </summary>
    public Func<ClaimsPrincipal, IReadOnlySet<string>> ResolveScopes { get; set; } = DefaultResolveScopes;

    /// <summary>Optional escape hatch to customize underlying <see cref="JwtBearerOptions"/>.</summary>
    public Action<JwtBearerOptions>? ConfigureJwtBearer { get; set; }

    public static string? DefaultResolveActor(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (principal.FindFirst("client_id")?.Value is { Length: > 0 } clientId)
        {
            return $"svc:{clientId}";
        }

        if (principal.FindFirst("preferred_username")?.Value is { Length: > 0 } username)
        {
            return $"user:{username}";
        }

        return principal.FindFirst("sub")?.Value is { Length: > 0 } subject
            ? $"user:{subject}"
            : null;
    }

    public static IReadOnlySet<string> DefaultResolveScopes(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var scopes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in principal.FindAll("scope"))
        {
            if (claim.Value is { Length: > 0 } raw)
            {
                foreach (var item in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    scopes.Add(item);
                }
            }
        }

        return scopes;
    }
}

/// <summary>
/// Maps a validated JWT bearer token's claims onto <see cref="ICurrentUser"/> using
/// <see cref="JwtAuthOptions.ResolveActor"/> and <see cref="JwtAuthOptions.ResolveScopes"/>.
/// </summary>
public sealed class JwtCurrentUser(IHttpContextAccessor accessor, JwtAuthOptions options) : ICurrentUser
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public string? Actor =>
        IsAuthenticated && Principal is not null
            ? options.ResolveActor(Principal)
            : null;

    public IReadOnlySet<string> Scopes =>
        IsAuthenticated && Principal is not null
            ? options.ResolveScopes(Principal)
            : new HashSet<string>(StringComparer.Ordinal);
}
