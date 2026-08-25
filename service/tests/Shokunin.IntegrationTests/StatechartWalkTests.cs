using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Loading;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The end-to-end proof for the runtime-hosting slice: a statechart entity created over the real HTTP
/// surface, moved by the real durable dispatcher, and read back through the real point-read endpoints,
/// on both persistence providers. Also the pinning proof -- a republished definition must never move an
/// entity that was created against an earlier version.
/// </summary>
/// <remarks>
/// Every fact in a subclass shares one host and one database, so each uses a distinct entity id. No
/// timing waits appear anywhere below: <c>StatechartDispatcher.Dispatch</c> runs the transition
/// workflow synchronously to completion (<c>ISyncWorkflowRunner.RunWorkflowSync</c>) under the entity
/// lock, so by the time it returns, the seq-fenced entity write and its transition-log append have both
/// committed. The activity workflow it launches runs off-stack, but nothing here observes it.
/// </remarks>
public abstract class StatechartWalkTests
{
    protected abstract Task<(HttpClient Client, IServiceProvider Services)> NewHost();

    [Fact]
    public async Task An_entity_created_over_HTTP_transitions_and_records_its_history()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);

        var created = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-WALK",
            definitionId = "feature-statechart",
            data = new { title = "walk", riskLevel = "low" }
        });
        created.IsSuccessStatusCode.Should().BeTrue();

        var dispatcher = services.GetRequiredService<IStatechartDispatcher>();
        await dispatcher.Dispatch("FEAT-WALK", new StateEvent("prd.approved", By: "tester"));

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/FEAT-WALK/transitions");
        transitions.GetArrayLength().Should().Be(1);
        transitions[0].GetProperty("from").GetString().Should().Be("plan");
        transitions[0].GetProperty("event").GetString().Should().Be("prd.approved");
        transitions[0].GetProperty("to").GetString().Should().Be("build");
        transitions[0].GetProperty("by").GetString().Should().Be("tester");

        var entity = await client.GetFromJsonAsync<JsonElement>("/v1/entities/FEAT-WALK");
        entity.GetProperty("state").GetString().Should().Be("build");
        entity.GetProperty("status").GetString().Should().Be("InProgress");
        entity.GetProperty("seq").GetInt64().Should().Be(1);
    }

    [Fact]
    public async Task A_republished_definition_does_not_move_a_live_entity()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);

        await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-PIN",
            definitionId = "feature-statechart",
            data = new { title = "pin", riskLevel = "low" }
        });
        var created = await client.GetFromJsonAsync<JsonElement>("/v1/entities/FEAT-PIN");
        var pinnedVersion = created.GetProperty("definitionVersion").GetInt32();

        // The republished version routes prd.approved to a new "review" state instead of "build". An
        // entity pinned to the earlier version must keep routing to "build".
        var republished = await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "feature-statechart", kind = "Statechart", text = FeatureChartWithReview
        });
        republished.IsSuccessStatusCode.Should().BeTrue();
        (await republished.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("version").GetInt32().Should().BeGreaterThan(pinnedVersion);

        var dispatcher = services.GetRequiredService<IStatechartDispatcher>();
        await dispatcher.Dispatch("FEAT-PIN", new StateEvent("prd.approved", By: "tester"));

        var after = await client.GetFromJsonAsync<JsonElement>("/v1/entities/FEAT-PIN");
        after.GetProperty("definitionVersion").GetInt32().Should().Be(pinnedVersion);
        after.GetProperty("state").GetString().Should().Be("build");
    }

    private static readonly string FeatureChart = File.ReadAllText("fixtures/feature.statechart.json");

    /// <summary>
    /// A one-step activity workflow that completes immediately. The step is a zero delay rather than a
    /// step body, because the loader resolves <c>stepType</c> through <c>IStepTypeRegistry</c> only for
    /// the shapes <c>SchemaStepStrategy</c> claims: a <c>delay</c> step is claimed by
    /// <c>DelayStrategy</c> first and never consults the registry, so this stub needs no step type
    /// registered in the host. Its terminal data carries no <c>event</c> member, so
    /// <c>ActivityOutcomeDispatcher</c> dispatches nothing back into the statechart when it completes,
    /// and the entity stays where the walk put it.
    /// </summary>
    private const string StubActivity = """
    {
      "id": "PLACEHOLDER",
      "version": 1,
      "steps": [ { "id": "done", "stepType": "noop", "delay": "00:00:00" } ]
    }
    """;

    /// <summary>
    /// Publishes the statechart and registers stub workflows for the activities it names.
    /// </summary>
    /// <remarks>
    /// The stubs exist in the TEST host only, never in Shokunin.Host. feature.statechart.json's build
    /// state declares activity "build-wf", and EnterStateStep launches a target state's activity AFTER
    /// ApplyTransitionStep has already committed the write, with both steps ErrorBehavior=Terminate, so
    /// an unregistered activity id leaves the entity persisted in "build", InProgress, with nothing
    /// running. That is why this slice boot-seeds no statechart: keeping the fixture and its stubs out
    /// of the deployed host means that silent stall cannot ship.
    /// </remarks>
    private static async Task PublishFeatureChartAndStubs(HttpClient client, IServiceProvider services)
    {
        var registry = services.GetRequiredService<IWorkflowRegistry>();
        var loader = services.GetRequiredService<ShokuninDefinitionLoader>();

        // Both facts in a subclass share one host, and RegisterWorkflow throws on a duplicate id.
        // workflow-core 3.14.0 has no IsRegistered predicate; GetDefinition returns null for an
        // unknown id, which is the only available probe.
        foreach (var activityId in new[] { "build-wf", "test-wf", "deploy-wf" })
        {
            if (registry.GetDefinition(activityId, 1) is not null) continue;
            registry.RegisterWorkflow(loader.Load(StubActivity.Replace("PLACEHOLDER", activityId)));
        }

        var response = await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "feature-statechart", kind = "Statechart", text = FeatureChart
        });
        response.IsSuccessStatusCode.Should().BeTrue();
    }

    /// <summary>feature.statechart.json with prd.approved routed to a new, activity-less "review" state
    /// instead of "build" -- the republished version the pinning proof must NOT be moved by.</summary>
    private const string FeatureChartWithReview = """
    {
      "entityType": "feature",
      "version": 1,
      "dataSchema": {
        "type": "object",
        "properties": {
          "title":     { "type": "string" },
          "riskLevel": { "enum": ["high", "medium", "low"] }
        },
        "required": ["title", "riskLevel"]
      },
      "initial": "plan",
      "states": {
        "plan":   { "on": { "prd.approved": [ { "to": "review" } ] } },
        "review": { "on": { "review.approved": [ { "to": "build" } ] } },
        "build":  { "activity": "build-wf",
                    "on": {
                      "build.succeeded": [ { "when": "data.riskLevel == 'high'", "to": "test" }, { "to": "deploy" } ],
                      "build.failed":    [ { "to": "build" } ]
                    } },
        "test":   { "activity": "test-wf",
                    "on": { "test.passed": [ { "to": "deploy" } ], "test.failed": [ { "to": "build" } ] } },
        "deploy": { "activity": "deploy-wf",
                    "on": {
                      "deploy.succeeded": [ { "to": "done" } ],
                      "deploy.timed-out": [ { "to": "build" } ]
                    } },
        "done":   { "terminal": true }
      }
    }
    """;
}

public class PostgresStatechartWalkTests : StatechartWalkTests, IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    protected override Task<(HttpClient, IServiceProvider)> NewHost()
    {
        var client = _factory.CreateClient();
        return Task.FromResult((client, _factory.Services));
    }
}

public class MongoStatechartWalkTests : StatechartWalkTests, IAsyncLifetime
{
    private readonly MongoAppFactory _factory = new();

    public Task InitializeAsync() => _factory.InitializeAsync();

    public Task DisposeAsync() => _factory.DisposeAsync();

    protected override Task<(HttpClient, IServiceProvider)> NewHost()
    {
        var client = _factory.CreateClient();
        return Task.FromResult((client, _factory.Services));
    }
}
