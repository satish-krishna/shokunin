using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The spec's second gate (docs/superpowers/specs/2026-08-27-auth-slice-5-design.md): "every endpoint
/// requires authorization, asserted by a test that enumerates registered endpoints, independent of
/// the analyzer -- a rule and a test that agree are worth more than either alone, and the test catches
/// an analyzer that is wrong rather than merely absent." SK0009 (EndpointAuthorizationAnalyzer) proves
/// this at compile time by walking C# syntax; this fact proves the same claim a completely different
/// way, over the actual ASP.NET Core routing table a booted host produces, so a defect in SK0009 itself
/// (a receiver check that resolves wrong, a scan that misses a shape) does not get to hide behind the
/// rule that is supposed to catch it.
/// </summary>
/// <remarks>
/// Every FastEndpoints route becomes a real ASP.NET Core RouteEndpoint, and Policies(...)/
/// AllowAnonymous() both resolve to the same ASP.NET Core authorization metadata this fact reads: an
/// IAuthorizeData entry for a policy, an IAllowAnonymous marker for explicit anonymity. Reading
/// EndpointDataSource rather than FastEndpoints' own internal endpoint catalog is what makes this
/// independent of SK0009, and it is a genuinely different failure surface, not a restatement of the
/// same one: FastEndpoints itself attaches a bare AuthorizeAttribute to every endpoint by default
/// (confirmed by mutation -- removing an endpoint's Policies(...) call left a bare AuthorizeAttribute
/// standing, not nothing), so the case SK0009 exists to catch (an author forgot to call Policies or
/// AllowAnonymous on an IEndpoint class) can never actually leave that class unauthorized at the
/// routing-table level -- FastEndpoints' own default already covers it, and SK0009's real value is
/// catching that gap even earlier, at build time, without booting a host. What this fact catches that
/// SK0009 cannot is a route registered OUTSIDE the FastEndpoints IEndpoint path entirely, since SK0009
/// only ever inspects types that implement IEndpoint: a raw call on IEndpointRouteBuilder (an
/// app.MapGet(...) added directly in HostComposition.ConfigurePipeline, say) is invisible to SK0009's
/// syntax scan by construction. Mutation-checked directly: a temporary
/// `app.MapGet("/v1/mutation-check-leak", () => "leak")` added to ConfigurePipeline made this fact fail
/// ("found {GET /v1/mutation-check-leak}"); reverting it turned the fact green again.
/// </remarks>
public class EndpointAuthorizationGateTests
{
    /// <summary>
    /// Routes exempted deliberately, named explicitly rather than skipped silently. `/health/live`
    /// cannot present a bearer token (an availability requirement, not an authorization choice) and
    /// already calls AllowAnonymous() explicitly in HostComposition.ConfigurePipeline. The OpenAPI
    /// document (`/swagger/v1/swagger.json`, `/swagger/v1/swagger.yaml`) and Scalar's UI (`/scalar/{
    /// documentName?}`) are exempted by the FallbackPolicy's AuthenticatedOrApiDocsRequirement rather
    /// than by an explicit per-endpoint AllowAnonymous() call, so their routes carry NEITHER
    /// IAuthorizeData NOR IAllowAnonymous metadata -- a real, deliberate exemption this fact must not
    /// mistake for a forgotten one. `_test_url_cache_` is not one of those three -- it surfaced only
    /// by actually running this fact against a booted host, which is exactly the kind of surprise a
    /// gate built on the real routing table is supposed to catch. It is FastEndpoints' own internal
    /// bookkeeping route (the library maps it itself, unconditionally, whenever FastEndpoints is
    /// wired at all -- HostComposition never calls anything named or shaped like it), not a route this
    /// API declares or a caller can reach as part of the contract, so it is out of scope for an
    /// endpoint-authorization gate the same way a framework's own plumbing is out of scope for SK0009,
    /// which only ever inspects types this repository declares.
    /// </summary>
    private static readonly HashSet<string> ExemptRoutePatterns = new(StringComparer.Ordinal)
    {
        "/health/live",
        "/swagger/v1/swagger.json",
        "/swagger/v1/swagger.yaml",
        "/scalar/{documentName?}",
        "_test_url_cache_",
    };

    [Fact]
    public async Task Every_registered_endpoint_except_the_named_exemptions_declares_authorization()
    {
        // No token is ever sent by this fact, and no request is ever made: the routing table is built
        // once the host is up, before any request reaches it. A placeholder Authority is enough, the
        // same as BootSmokeTests' non-authentication-exercising facts.
        var factory = new SkeletonAppFactory { Authority = "https://localhost/realms/gate-test-placeholder" };
        await ((IAsyncLifetime)factory).InitializeAsync();
        try
        {
            _ = factory.CreateClient();

            var dataSource = factory.Services.GetRequiredService<EndpointDataSource>();
            var routeEndpoints = dataSource.Endpoints.OfType<RouteEndpoint>().ToList();

            // A gate that silently checks zero endpoints is worse than no gate: it would stay green
            // forever regardless of what HostComposition actually wires. This host composes every
            // module (ModuleDiscovery.DiscoverAndRegister with no filter), so the 12 production
            // endpoints this slice protects must all be present.
            routeEndpoints.Should().NotBeEmpty();

            var unprotected = routeEndpoints
                .Where(e => !ExemptRoutePatterns.Contains(e.RoutePattern.RawText ?? string.Empty))
                .Where(e =>
                    e.Metadata.GetMetadata<IAuthorizeData>() is null &&
                    e.Metadata.GetMetadata<IAllowAnonymous>() is null)
                .Select(e => $"{string.Join(',', e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? Array.Empty<string>())} {e.RoutePattern.RawText}")
                .ToList();

            unprotected.Should().BeEmpty(
                "every production endpoint must declare either a policy or explicit anonymity " +
                "(SK0009's build-time claim, proven again here at the routing-table level)");
        }
        finally
        {
            await ((IAsyncLifetime)factory).DisposeAsync();
        }
    }
}
