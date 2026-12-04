using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The entity creation surface end to end through the real host: real persistence, real
/// schema initializers, real module discovery, and the real statechart runtime. Every fact shares one
/// database with its siblings (see this suite's subclasses), so each uses a distinct entity id.</summary>
public abstract class EntityEndpointTests
{
    protected abstract Task<HttpClient> NewClient();

    private static readonly string FeatureChart = File.ReadAllText("fixtures/feature.statechart.json");

    private async Task<int> PublishFeatureChart(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "feature-statechart", kind = "Statechart", text = FeatureChart
        });
        response.IsSuccessStatusCode.Should().BeTrue();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("version").GetInt32();
    }

    [Fact]
    public async Task Creates_an_entity_pinned_to_the_latest_version()
    {
        var client = await NewClient();
        var version = await PublishFeatureChart(client);

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-1",
            definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "high" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location!.ToString().Should().Be("/v1/entities/FEAT-1");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("definitionVersion").GetInt32().Should().Be(version);
        body.GetProperty("entityType").GetString().Should().Be("feature");
        body.GetProperty("state").GetString().Should().Be("plan");
        body.GetProperty("status").GetString().Should().Be("WaitingOnHuman");
    }

    [Fact]
    public async Task Rejects_a_duplicate_id_with_409()
    {
        var client = await NewClient();
        await PublishFeatureChart(client);
        var payload = new
        {
            id = "FEAT-DUP",
            definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "low" }
        };
        (await client.PostAsJsonAsync("/v1/entities", payload)).StatusCode
            .Should().Be(HttpStatusCode.Created);

        var second = await client.PostAsJsonAsync("/v1/entities", payload);

        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Rejects_an_unknown_definition_with_404()
    {
        var client = await NewClient();

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-2", definitionId = "no-such-chart", data = new { }
        });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Rejects_an_unknown_explicit_version_with_404()
    {
        var client = await NewClient();
        await PublishFeatureChart(client);

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-3", definitionId = "feature-statechart", version = 99,
            data = new { title = "x", riskLevel = "low" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Rejects_a_workflow_definition_with_400()
    {
        var client = await NewClient();
        await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "some-workflow", kind = "Workflow",
            text = """{"id":"some-workflow","version":1,"metadata":{"displayName":"Some Workflow","description":"Test workflow.","category":"Test"},"steps":[{"id":"wait","stepType":"noop","waitFor":{"event":"ping","key":"k"}}]}"""
        });

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-4", definitionId = "some-workflow", data = new { }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Rejects_data_that_violates_the_data_schema_with_400()
    {
        var client = await NewClient();
        await PublishFeatureChart(client);

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-5", definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "catastrophic" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Rejects_an_id_containing_a_slash_with_400()
    {
        var client = await NewClient();
        await PublishFeatureChart(client);

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT/6", definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "low" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Rejects_a_statechart_whose_initial_state_declares_an_activity_with_400()
    {
        var client = await NewClient();
        await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "bad-initial-activity-statechart", kind = "Statechart", text = BadInitialActivityChart
        });

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-7", definitionId = "bad-initial-activity-statechart", data = new { }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Reads_back_a_created_entity()
    {
        var client = await NewClient();
        var version = await PublishFeatureChart(client);
        await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-READ", definitionId = "feature-statechart",
            data = new { title = "hello", riskLevel = "high" }
        });

        var response = await client.GetAsync("/v1/entities/FEAT-READ");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("id").GetString().Should().Be("FEAT-READ");
        body.GetProperty("definitionVersion").GetInt32().Should().Be(version);
        body.GetProperty("state").GetString().Should().Be("plan");
        body.GetProperty("seq").GetInt64().Should().Be(0);
        body.GetProperty("data").GetProperty("title").GetString().Should().Be("hello");
    }

    [Fact]
    public async Task Returns_404_for_an_unknown_entity()
    {
        var client = await NewClient();

        (await client.GetAsync("/v1/entities/nope")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Returns_an_empty_transition_list_for_a_freshly_created_entity()
    {
        var client = await NewClient();
        await PublishFeatureChart(client);
        await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-LOG", definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "low" }
        });

        var response = await client.GetAsync("/v1/entities/FEAT-LOG/transitions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement>())
            .GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Returns_404_for_the_transitions_of_an_unknown_entity()
    {
        var client = await NewClient();

        (await client.GetAsync("/v1/entities/nope/transitions")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    private const string BadInitialActivityChart = """
    {
      "entityType": "bad-initial-activity",
      "version": 1,
      "dataSchema": { "type": "object" },
      "initial": "build",
      "states": {
        "build": { "activity": "build-wf", "on": { "build.succeeded": [ { "to": "done" } ] } },
        "done":  { "terminal": true }
      }
    }
    """;
}

[Collection(KeycloakCollection.Name)]
public class PostgresEntityEndpointTests(KeycloakFixture keycloak) : EntityEndpointTests, IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    protected override async Task<HttpClient> NewClient() =>
        _factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));
}

[Collection(KeycloakCollection.Name)]
public class MongoEntityEndpointTests(KeycloakFixture keycloak) : EntityEndpointTests, IAsyncLifetime
{
    private readonly MongoAppFactory _factory = new() { Authority = keycloak.Authority };

    public Task InitializeAsync() => _factory.InitializeAsync();

    public Task DisposeAsync() => _factory.DisposeAsync();

    protected override async Task<HttpClient> NewClient() =>
        _factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));
}
