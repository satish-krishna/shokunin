using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The catalog's id guard. Before it existed, a 300-character id was a 22001 string-data truncation
/// surfacing as a 500 on Postgres and a clean 201 on Mongo — a divergence in BEHAVIOR, not merely in
/// error mapping — and a '/' in an id broke the /v1/definitions/{id} route.
/// </summary>
[Collection(KeycloakCollection.Name)]
public class DefinitionIdGuardTests(KeycloakFixture keycloak) : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_factory).InitializeAsync();
        _client = _factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));
    }

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    private const string Statechart = """
        {"version":1,"entityType":"ticket","initial":"open","states":{"open":{"on":{}}}}
        """;

    [Fact]
    public async Task An_over_long_id_is_rejected_at_publish()
    {
        var response = await _client.PostAsJsonAsync(
            "/v1/definitions",
            new { id = new string('x', 300), kind = "Statechart", text = Statechart });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("200 characters", "the guard, not the loader, must be what rejects this");
    }

    [Fact]
    public async Task An_id_containing_a_slash_is_rejected_at_publish()
    {
        var response = await _client.PostAsJsonAsync(
            "/v1/definitions",
            new { id = "some/id", kind = "Statechart", text = Statechart });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_over_long_id_on_a_read_route_is_a_bad_request_not_a_not_found()
    {
        // An id that cannot legally exist is a malformed request, not a missing resource.
        var response = await _client.GetAsync($"/v1/definitions/{new string('x', 300)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
