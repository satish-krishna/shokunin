using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Shokunin.SharedKernel;

namespace Shokunin.Host.Security;

/// <summary>
/// <see cref="ICurrentUser"/> for local token authorization mode. Surfaces the configured local actor
/// and granted scopes only when the request was authenticated by <see cref="LocalTokenAuthenticationHandler"/>,
/// staying unauthenticated/null on anonymous endpoints such as <c>/health/live</c>.
/// </summary>
internal sealed class LocalCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public string? Actor =>
        IsAuthenticated
            ? Principal!.FindFirst(LocalTokenDefaults.ActorClaimType)?.Value
            : null;

    public IReadOnlySet<string> Scopes =>
        Principal?.FindFirst("scope")?.Value is { Length: > 0 } raw
            ? raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet()
            : new HashSet<string>();
}
