using System.Net;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

[Collection(KeycloakCollection.Name)]
public class AuthorizationTests(KeycloakFixture keycloak) : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    [Fact]
    public async Task A_token_without_the_required_scope_is_403_not_401()
    {
        // The distinction matters: collapsing them makes a permissions bug look like a login bug.
        var client = _factory.CreateClient();
        var token = await keycloak.ServiceTokenAsync("definitions:read");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsync("/v1/definitions", JsonContent());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_token_with_the_required_scope_reaches_the_endpoint()
    {
        var client = _factory.CreateClient();
        var token = await keycloak.ServiceTokenAsync("entities:read");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/v1/entities");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static System.Net.Http.StringContent JsonContent() =>
        new("{}", System.Text.Encoding.UTF8, "application/json");
}
