using System.Net;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Routing contract checks for the workflow-instance HTTP surface (<c>/v1/instances/{id}</c>).
/// </summary>
[Collection(KeycloakCollection.Name)]
public class InstanceEndpointTests(KeycloakFixture keycloak)
{
    /// <summary>Proves the version segment is real routing, not an additive alias: the
    /// pre-Task-4 unversioned path must no longer resolve to anything. Needs a real token, not just
    /// an authenticated-but-scopeless one: an unmatched route falls under the same default-deny
    /// fallback policy as a matched one (ASP.NET Core's routing gives an unauthenticated caller no
    /// signal distinguishing "wrong route" from "no token" -- both answer 401), so proving the ROUTE
    /// itself is gone, rather than merely proving the caller is unauthenticated, needs a caller who
    /// would otherwise be let all the way through.</summary>
    [Fact]
    public async Task Unversioned_instance_route_is_not_served()
    {
        var factory = new SkeletonAppFactory { Authority = keycloak.Authority };
        await ((IAsyncLifetime)factory).InitializeAsync();
        try
        {
            var client = factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));

            var response = await client.GetAsync("/instances/does-not-matter");

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await ((IAsyncLifetime)factory).DisposeAsync();
        }
    }
}
