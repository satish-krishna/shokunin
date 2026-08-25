using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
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
            text = File.ReadAllText("fixtures/triage-workflow.json")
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
}

public class PostgresEntityEndpointTests : EntityEndpointTests, IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    protected override Task<HttpClient> NewClient() => Task.FromResult(_factory.CreateClient());
}

public class MongoEntityEndpointTests : EntityEndpointTests, IAsyncLifetime
{
    private readonly MongoAppFactory _factory = new();

    public Task InitializeAsync() => _factory.InitializeAsync();

    public Task DisposeAsync() => _factory.DisposeAsync();

    protected override Task<HttpClient> NewClient() => Task.FromResult(_factory.CreateClient());
}
