using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

[Collection(KeycloakCollection.Name)]
public class OpenApiDocumentTests(KeycloakFixture keycloak) : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_factory).InitializeAsync();
        _client = _factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task The_document_is_served_and_lists_the_versioned_instance_route()
    {
        var client = _client;

        var response = await client.GetAsync("/openapi/v1.json");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("paths")
            .TryGetProperty("/v1/instances/{id}", out _).Should().BeTrue();
    }

    /// <summary>
    /// The exemption this class's other facts don't prove: every OTHER fact here presents a token, so
    /// nothing would fail if the default-deny FallbackPolicy quietly started applying to the doc again.
    /// This is what tools/codegen/dump-spec.ts actually depends on -- it boots the host and fetches this
    /// exact URL with no Authorization header at all -- so the fact uses a bare, unauthenticated
    /// HttpClient rather than _client.
    /// </summary>
    [Fact]
    public async Task The_document_is_reachable_with_no_bearer_token()
    {
        using var anonymous = _factory.CreateClient();

        var response = await anonymous.GetAsync("/openapi/v1.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// Pins each creating endpoint's declared success status against what it actually returns. Nothing
    /// else in the suite proved this: codegen-drift catches a CHANGE to the committed openapi.json, but
    /// not an initial mismatch between what Configure() declares and what SendResultAsync actually
    /// sends -- which is how CreateEntityEndpoint shipped documented as 200 while returning 201, still
    /// live in the committed client until this fact caught it (see ROADMAP's Slice 3 write-up).
    /// </summary>
    private static async Task<HashSet<string>> DeclaredSuccessStatuses(
        HttpClient client, string path, string method)
    {
        var document = await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        var responses = document.GetProperty("paths").GetProperty(path).GetProperty(method).GetProperty("responses");

        return responses.EnumerateObject()
            .Select(p => p.Name)
            .Where(name => name.StartsWith('2'))
            .ToHashSet();
    }

    [Fact]
    public async Task Creating_an_entity_returns_the_status_the_document_declares()
    {
        var client = _client;
        await StatechartFixtures.PublishFeatureChartAndStubs(client, _factory.Services);

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "OPENAPI-ENTITY",
            definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "low" },
        });

        var declared = await DeclaredSuccessStatuses(client, "/v1/entities", "post");
        declared.Should().Contain(((int)response.StatusCode).ToString());
    }

    [Fact]
    public async Task Submitting_a_command_returns_the_status_the_document_declares()
    {
        var client = _client;
        await StatechartFixtures.PublishFeatureChartAndStubs(client, _factory.Services);
        await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "OPENAPI-COMMAND",
            definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "low" },
        });

        var response = await client.PostAsJsonAsync(
            "/v1/entities/OPENAPI-COMMAND/commands",
            new { commandId = "openapi-command-1", @event = "prd.approved" });

        var declared = await DeclaredSuccessStatuses(client, "/v1/entities/{id}/commands", "post");
        declared.Should().Contain(((int)response.StatusCode).ToString());
    }

    [Fact]
    public async Task Listing_entities_returns_the_status_the_document_declares()
    {
        var client = _client;

        var response = await client.GetAsync("/v1/entities?limit=1");

        var declared = await DeclaredSuccessStatuses(client, "/v1/entities", "get");
        declared.Should().Contain(((int)response.StatusCode).ToString());
    }

    [Fact]
    public async Task Publishing_a_definition_returns_a_status_the_document_declares()
    {
        var client = _client;

        var response = await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "openapi-definition",
            kind = "Statechart",
            text = """{"version":1,"entityType":"ticket","initial":"open","states":{"open":{"on":{}}}}""",
        });

        var declared = await DeclaredSuccessStatuses(client, "/v1/definitions", "post");
        declared.Should().Contain(((int)response.StatusCode).ToString());
    }

    [Fact]
    public async Task Discovery_endpoints_are_documented_with_object_schemas_rather_than_void_JsonElement()
    {
        var response = await _client.GetAsync("/openapi/v1.json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();

        using var document = JsonDocument.Parse(body);
        var paths = document.RootElement.GetProperty("paths");
        foreach (var expectedPath in new[]
        {
            "/v1/discovery/steps",
            "/v1/discovery/steps/{logicalName}",
            "/v1/discovery/workflows",
            "/v1/discovery/workflows/{id}",
            "/v1/discovery/capabilities",
        })
        {
            paths.TryGetProperty(expectedPath, out _).Should().BeTrue($"OpenAPI should document {expectedPath}");
        }

        // Verify DiscoveryStepResponse schema fields use object-typed dictionaries rather than empty JsonElement schemas.
        var stepSchema = document.RootElement
            .GetProperty("components")
            .GetProperty("schemas")
            .GetProperty("ShokuninModulesDiscoveryTransportDiscoveryStepResponse")
            .GetProperty("properties");

        stepSchema.GetProperty("inputSchema").ToString().Should().NotContain("SystemTextJsonJsonElement");
        stepSchema.GetProperty("outputSchema").ToString().Should().NotContain("SystemTextJsonJsonElement");
        stepSchema.GetProperty("configSchema").ToString().Should().NotContain("SystemTextJsonJsonElement");
    }
}
