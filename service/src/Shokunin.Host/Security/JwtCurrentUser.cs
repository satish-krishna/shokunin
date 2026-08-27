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
    /// "user:{sub}" for a human principal and "svc:{client_id}" for a service one. The kind carries
    /// no authorization logic -- a service is a principal holding different scopes -- but it is
    /// what a TransitionRecord's By field records, so the distinction is worth keeping visible.
    /// </summary>
    public string? Actor
    {
        get
        {
            if (!IsAuthenticated) return null;

            // A client-credentials token has no distinct end user: its subject IS the service
            // account, so azp is what names the caller usefully.
            var clientId = Principal!.FindFirst("azp")?.Value;
            var subject = Principal.FindFirst("sub")?.Value;

            if (Principal.FindFirst("preferred_username")?.Value is { Length: > 0 } username)
                return $"user:{username}";

            return clientId is { Length: > 0 } ? $"svc:{clientId}"
                 : subject is { Length: > 0 } ? $"user:{subject}"
                 : null;
        }
    }

    public IReadOnlySet<string> Scopes =>
        Principal?.FindFirst(ScopeClaim)?.Value is { Length: > 0 } raw
            ? raw.Split(' ', System.StringSplitOptions.RemoveEmptyEntries).ToHashSet()
            : new HashSet<string>();
}
