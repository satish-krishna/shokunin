using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

namespace Shokunin.Host.Security;

/// <summary>
/// The default-deny fallback policy's actual requirement: authenticated, OR the request is for the API
/// docs (Swagger/Scalar). Replaces a plain <c>RequireAuthenticatedUser()</c> fallback specifically so
/// the docs endpoints can be exempted without touching middleware ordering -- see
/// <c>HostComposition.ConfigurePipeline</c>'s remarks for why an <c>app.UseWhen(...)</c> path-scoped
/// middleware branch does not reliably exempt them in this host.
/// </summary>
internal sealed class AuthenticatedOrApiDocsRequirement : IAuthorizationRequirement;

internal sealed class AuthenticatedOrApiDocsHandler(IHttpContextAccessor accessor)
    : AuthorizationHandler<AuthenticatedOrApiDocsRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, AuthenticatedOrApiDocsRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            context.Succeed(requirement);
        }
        else if (accessor.HttpContext is { } http && HostComposition.IsApiDocsPath(http.Request.Path))
        {
            // The fallback policy runs for a request matching NO endpoint at all (NSwag's doc/UI
            // middleware is never routed through UseEndpoints), so context.Resource is null here --
            // IHttpContextAccessor is the only way to see which path is actually being requested.
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
