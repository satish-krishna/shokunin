using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

[Collection(KeycloakCollection.Name)]
public class ErrorContractTests(KeycloakFixture keycloak) : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };

    public async Task InitializeAsync() => await ((IAsyncLifetime)_factory).InitializeAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task A_malformed_instance_id_is_problem_details()
    {
        var client = _factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));

        var response = await client.GetAsync("/v1/instances/no-such-instance");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    // A hard-coded GUID literal, not a freshly generated one: a test whose input changes per run
    // is a test you cannot reproduce from a failure report. This id is well-formed but exercises
    // a different branch of GetInstanceStatusEndpoint than the malformed-id case above -- the
    // provider issues the query and either returns null or throws InvalidOperationException,
    // never FormatException, because a GUID this shaped never fails Guid parsing.
    [Fact]
    public async Task A_well_formed_but_unknown_instance_id_is_problem_details()
    {
        var client = _factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));

        var response = await client.GetAsync("/v1/instances/00000000-0000-0000-0000-000000000000");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task A_validation_failure_is_problem_details()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/v1/__test/echo", new { name = "" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task An_unhandled_exception_is_problem_details_and_leaks_nothing()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/v1/__test/throw");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        body.Should().Contain("correlationId");
        body.Should().NotContain("deliberate test failure");
        body.Should().NotContain("Exception");
        body.Should().NotContain("at Shokunin");
    }
}
