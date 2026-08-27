using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Shokunin.SharedKernel;

namespace Shokunin.Host.Security;

/// <summary>
/// Maps a validated bearer token's claims onto the module-facing seam. The host owns this because
/// it is the only place that knows where identity came from; ICurrentUser stays a small shape and
/// deliberately not a ClaimsPrincipal, so HTTP and claims never reach a module.
/// </summary>
internal sealed class JwtCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    /// <summary>Keycloak issues scopes as one space-delimited string, not as repeated claims.</summary>
    private const string ScopeClaim = "scope";

    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    /// <summary>
    /// "user:{preferred_username}" (or "user:{sub}" as a fallback) for a human principal and
    /// "svc:{client_id}" for a service one. The kind carries no authorization logic -- a service is
    /// a principal holding different scopes -- but it is what a TransitionRecord's By field records,
    /// so the distinction is worth keeping visible.
    /// </summary>
    /// <remarks>
    /// The discriminator is the "client_id" claim, not "azp". Keycloak sets "azp" to the requesting
    /// client on every token regardless of flow (issuedFor runs unconditionally), so its presence
    /// proves nothing about principal kind -- a real human logging in through shokunin-ui carries an
    /// azp of "shokunin-ui" just as reliably as a client-credentials call carries "shokunin-svc".
    /// "client_id" is different: it is emitted only by the "service_account" scope's protocol
    /// mapper, a default scope on shokunin-svc (the only client-credentials client in this realm)
    /// and absent from every interactive client's scope set. Verified against a live token dump:
    /// shokunin-svc's client-credentials token carries both "azp":"shokunin-svc" and
    /// "client_id":"shokunin-svc"; a shokunin-ui password-grant token carries only "azp":"shokunin-
    /// ui" and no "client_id" claim at all. "profile" is a default scope on BOTH clients, so
    /// preferred_username alone cannot be trusted either -- shokunin-svc's service-account user is
    /// itself named "service-account-shokunin-svc", so checking preferred_username first mislabels
    /// every service token as that "user".
    /// </remarks>
    public string? Actor
    {
        get
        {
            if (!IsAuthenticated) return null;

            if (Principal!.FindFirst("client_id")?.Value is { Length: > 0 } clientId)
                return $"svc:{clientId}";

            if (Principal.FindFirst("preferred_username")?.Value is { Length: > 0 } username)
                return $"user:{username}";

            return Principal.FindFirst("sub")?.Value is { Length: > 0 } subject
                ? $"user:{subject}"
                : null;
        }
    }

    public IReadOnlySet<string> Scopes =>
        Principal?.FindFirst(ScopeClaim)?.Value is { Length: > 0 } raw
            ? raw.Split(' ', System.StringSplitOptions.RemoveEmptyEntries).ToHashSet()
            : new HashSet<string>();
}
