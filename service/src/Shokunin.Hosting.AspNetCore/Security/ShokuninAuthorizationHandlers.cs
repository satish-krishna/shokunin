using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Shokunin.SharedKernel;

namespace Shokunin.Hosting.AspNetCore.Security;

/// <summary>
/// Requires one named Shokunin scope (from <see cref="Scopes"/>). Evaluated uniformly through
/// <see cref="ICurrentUser"/> so every auth provider (JWT/OIDC, LocalToken, or custom host auth)
/// maps its principal into <see cref="ICurrentUser.Scopes"/> in one place.
/// </summary>
public sealed class ScopeRequirement(string scope) : IAuthorizationRequirement
{
    public string Scope { get; } = scope;
}

/// <summary>
/// Scoped authorization handler evaluating <see cref="ScopeRequirement"/> against the request's
/// <see cref="ICurrentUser"/>.
/// </summary>
public sealed class ScopeHandler(ICurrentUser currentUser) : AuthorizationHandler<ScopeRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, ScopeRequirement requirement)
    {
        if (currentUser.IsAuthenticated && currentUser.Scopes.Contains(requirement.Scope))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Default-deny fallback policy requirement for dedicated Shokunin hosts: requires an authenticated
/// caller unless the request targets configured API docs paths (OpenAPI/Scalar).
/// </summary>
public sealed class AuthenticatedOrApiDocsRequirement : IAuthorizationRequirement;

public sealed class AuthenticatedOrApiDocsHandler(
    IHttpContextAccessor accessor,
    ShokuninWebOptions webOptions)
    : AuthorizationHandler<AuthenticatedOrApiDocsRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, AuthenticatedOrApiDocsRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            context.Succeed(requirement);
        }
        else if (webOptions.MapApiDocs
                 && accessor.HttpContext is { } http
                 && webOptions.IsApiDocsPath(http.Request.Path))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
