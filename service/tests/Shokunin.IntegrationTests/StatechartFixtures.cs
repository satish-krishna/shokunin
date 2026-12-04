using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Workflows.Loading;
using WorkflowCore.Interface;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The feature statechart fixture and its stub activity registration, shared by every end-to-end
/// suite that needs a live "feature-statechart" definition over a real host. Extracted out of
/// <see cref="StatechartWalkTests"/> rather than copied, so a change to the fixture or its stubs
/// reaches every suite that depends on them.
/// </summary>
internal static class StatechartFixtures
{
    internal static readonly string FeatureChart = File.ReadAllText("fixtures/feature.statechart.json");

    /// <summary>
    /// A one-step activity workflow that stays parked in flight (1-hour delay) rather than
    /// completing immediately, so tests that transition into an activity-bearing state and assert
    /// <c>InProgress</c> observe an active, non-settled activity. Uses a <c>delay</c> step claimed by
    /// <c>DelayStrategy</c> so no custom <c>stepType</c> needs to be registered.
    /// </summary>
    private const string StubActivity = """
    {
      "id": "PLACEHOLDER",
      "version": 1,
      "metadata": {
        "displayName": "Stub Activity",
        "description": "Long-running delay stub for integration tests.",
        "category": "Test"
      },
      "steps": [ { "id": "done", "stepType": "noop", "delay": "01:00:00" } ]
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
    internal static async Task PublishFeatureChartAndStubs(HttpClient client, IServiceProvider services)
    {
        var registry = services.GetRequiredService<IWorkflowRegistry>();
        var loader = services.GetRequiredService<ShokuninDefinitionLoader>();

        // Every fact in a subclass shares one host, and RegisterWorkflow throws on a duplicate id.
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
}
