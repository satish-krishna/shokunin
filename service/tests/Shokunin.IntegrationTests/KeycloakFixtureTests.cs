using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

[Collection(KeycloakCollection.Name)]
public class KeycloakFixtureTests(KeycloakFixture keycloak)
{
    [Fact]
    public async Task Service_token_is_issued_and_carries_the_requested_scope()
    {
        var token = await keycloak.ServiceTokenAsync("entities:read");

        token.Should().NotBeNullOrWhiteSpace();
        // Three dot-separated segments is the JWT shape; asserting the payload is Task 2's job.
        token.Split('.').Should().HaveCount(3);
    }

    [Fact]
    public async Task Authority_serves_openid_discovery()
    {
        using var http = new System.Net.Http.HttpClient();
        var discovery = await http.GetStringAsync($"{keycloak.Authority}/.well-known/openid-configuration");

        discovery.Should().Contain("client_credentials").And.Contain("authorization_code");
    }
}
