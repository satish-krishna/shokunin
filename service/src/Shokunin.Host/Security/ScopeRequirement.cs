using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;

namespace Shokunin.Host.Security;

/// <summary>Requires one named scope. Keycloak issues scopes as a single space-delimited claim,
/// so this splits rather than looking for repeated claims.</summary>
internal sealed class ScopeRequirement(string scope) : IAuthorizationRequirement
{
    public string Scope { get; } = scope;
}

internal sealed class ScopeHandler : AuthorizationHandler<ScopeRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, ScopeRequirement requirement)
    {
        var granted = context.User.FindFirst("scope")?.Value;

        if (granted is { Length: > 0 }
            && granted.Split(' ', System.StringSplitOptions.RemoveEmptyEntries).Contains(requirement.Scope))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
