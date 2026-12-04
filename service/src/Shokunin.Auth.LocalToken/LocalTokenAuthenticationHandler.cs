using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shokunin.SharedKernel;

namespace Shokunin.Auth.LocalToken;

public static class LocalTokenDefaults
{
    public const string AuthenticationScheme = "LocalToken";
    public const string ActorClaimType = "shokunin_local_actor";
    public const string DefaultActor = "user:local";
    public const string LocalModeValue = "Local";
}

public sealed class LocalTokenAuthenticationOptions : AuthenticationSchemeOptions
{
    public string ExpectedToken { get; set; } = string.Empty;

    public string Actor { get; set; } = LocalTokenDefaults.DefaultActor;

    public IReadOnlyCollection<string> GrantedScopes { get; set; } = Scopes.All;
}

/// <summary>
/// Bearer-token authentication handler for a single-user desktop host bound to loopback (no OIDC/Keycloak).
/// Validates <c>Authorization: Bearer &lt;token&gt;</c> against the per-launch token using constant-time
/// comparison and rejects non-loopback remote connections.
/// </summary>
public sealed class LocalTokenAuthenticationHandler(
    IOptionsMonitor<LocalTokenAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<LocalTokenAuthenticationOptions>(options, logger, encoder)
{
    private const string BearerPrefix = "Bearer ";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(header)
            || !header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var provided = header[BearerPrefix.Length..].Trim();
        if (string.IsNullOrEmpty(provided))
        {
            return Task.FromResult(AuthenticateResult.Fail("Bearer token is missing."));
        }

        if (Context.Connection.RemoteIpAddress is { } remoteIp
            && !LoopbackAddressValidator.IsLoopbackIp(remoteIp))
        {
            return Task.FromResult(
                AuthenticateResult.Fail("Local token authentication is restricted to loopback connections."));
        }

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(Options.ExpectedToken));
        if (!CryptographicOperations.FixedTimeEquals(providedHash, expectedHash))
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid local bearer token."));
        }

        var grantedScopes = Options.GrantedScopes is { Count: > 0 }
            ? string.Join(' ', Options.GrantedScopes)
            : string.Empty;

        var claims = new[]
        {
            new Claim("sub", Options.Actor),
            new Claim(LocalTokenDefaults.ActorClaimType, Options.Actor),
            new Claim("scope", grantedScopes),
        };

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}

/// <summary>
/// <see cref="ICurrentUser"/> for local token authorization mode. Surfaces the configured local actor
/// and granted scopes only when authenticated by <see cref="LocalTokenAuthenticationHandler"/>.
/// </summary>
public sealed class LocalCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public string? Actor =>
        IsAuthenticated
            ? Principal!.FindFirst(LocalTokenDefaults.ActorClaimType)?.Value
            : null;

    public IReadOnlySet<string> Scopes =>
        IsAuthenticated && Principal?.FindFirst("scope")?.Value is { Length: > 0 } raw
            ? raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
}
