using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

[Collection(KeycloakCollection.Name)]
public class AuthenticationTests(KeycloakFixture keycloak) : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    [Fact]
    public async Task A_request_with_no_token_is_rejected_with_401()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/v1/entities/does-not-matter");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "an unauthenticated request must be turned away before it reaches an endpoint");
    }

    [Fact]
    public async Task A_request_with_a_valid_token_is_not_rejected_as_unauthenticated()
    {
        var client = _factory.CreateClient();
        var token = await keycloak.ServiceTokenAsync("entities:read");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/v1/entities/unknown-id");

        // 404 for an unknown entity is the right answer here; what matters is that it is not 401.
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_garbage_token_is_rejected_with_401()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-token");

        var response = await client.GetAsync("/v1/entities/does-not-matter");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
