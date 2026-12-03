using System;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shokunin.SharedKernel;

namespace Shokunin.Host.Security;

internal static class LocalTokenDefaults
{
    public const string AuthenticationScheme = "LocalToken";
    public const string ActorClaimType = "shokunin_local_actor";
    public const string DefaultActor = "user:local";
    public const string LocalModeValue = "Local";
    public const string JwtModeValue = "Jwt";
}

internal sealed class LocalTokenAuthenticationOptions : AuthenticationSchemeOptions
{
    public string ExpectedToken { get; set; } = string.Empty;
    public string Actor { get; set; } = LocalTokenDefaults.DefaultActor;
}

/// <summary>
/// Bearer-token authentication handler for a single-user desktop host bound to loopback (no Keycloak).
/// Validates <c>Authorization: Bearer &lt;token&gt;</c> against the per-launch token passed via
/// <c>Security:LocalToken</c> using constant-time comparison and grants all Shokunin scopes on match.
/// </summary>
internal sealed class LocalTokenAuthenticationHandler(
    IOptionsMonitor<LocalTokenAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<LocalTokenAuthenticationOptions>(options, logger, encoder)
{
    private const string BearerPrefix = "Bearer ";
    private static readonly string AllScopesClaimValue = string.Join(' ', Scopes.All);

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

        var claims = new[]
        {
            new Claim("sub", Options.Actor),
            new Claim(LocalTokenDefaults.ActorClaimType, Options.Actor),
            new Claim("scope", AllScopesClaimValue),
        };

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}
