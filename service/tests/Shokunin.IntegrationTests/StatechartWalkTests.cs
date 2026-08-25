using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using Shokunin.Workflows.Loading;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The end-to-end proof for the runtime-hosting slice: a statechart entity created over the real HTTP
/// surface, moved by the real durable dispatcher, and read back through the real point-read endpoints,
/// on both persistence providers. Also the pinning proof -- a republished definition must never move an
/// entity that was created against an earlier version.
/// </summary>
/// <remarks>
/// Every fact in a subclass shares one host and one database, so each uses a distinct entity id.
/// <c>StatechartDispatcher.Dispatch</c> runs the transition workflow synchronously to completion
/// (<c>ISyncWorkflowRunner.RunWorkflowSync</c>) under the entity lock, so by the time it returns, the
/// seq-fenced entity write and its transition-log append have both committed. The activity workflow it
/// launches runs off-stack, which is why exactly one fact below
/// (<see cref="A_completed_activity_routes_its_outcome_back_and_advances_the_entity"/>) polls: it is
/// the only one that observes what the activity does after the dispatch call returns.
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

    /// <summary>
    /// The activity spine's route-back proof, and the one thing in this slice that fails if
    /// <c>ActivityLifecycleSubscriber.Subscribe()</c> is never called: a completed activity workflow
    /// whose terminal data carries an <c>event</c> must be read back by the subscriber and dispatched
    /// into the statechart, advancing the entity out of the state that launched it.
    /// </summary>
    /// <remarks>
    /// The entity is created with <c>riskLevel: "high"</c> deliberately, so <c>build.succeeded</c>
    /// resolves through the guarded branch into "test", whose activity is the silent stub -- the walk
    /// therefore comes to rest instead of chaining onward, and the assertion has a stable target.
    /// </remarks>
    [Fact]
    public async Task A_completed_activity_routes_its_outcome_back_and_advances_the_entity()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);

        // Its own definition id, so the other two facts keep the silent build-wf stub and stay put.
        var published = await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = RoutingChartId, kind = "Statechart", text = FeatureChartWithEmittingBuild
        });
        published.IsSuccessStatusCode.Should().BeTrue();

        var created = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-ROUTE",
            definitionId = RoutingChartId,
            data = new { title = "route-back", riskLevel = "high" }
        });
        created.IsSuccessStatusCode.Should().BeTrue();

        var dispatcher = services.GetRequiredService<IStatechartDispatcher>();
        await dispatcher.Dispatch("FEAT-ROUTE", new StateEvent("prd.approved", By: "tester"));

        // Everything past this point happens OFF the dispatch stack: build-emit-wf runs on the
        // workflow-core host queue, the subscriber observes its completion, and only then is
        // build.succeeded dispatched back. Hence the poll.
        var state = await PollForState(client, "FEAT-ROUTE", "test");
        state.Should().Be(
            "test",
            "a completed activity's emitted event must route back through ActivityLifecycleSubscriber "
            + "and advance the entity out of 'build'");

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/FEAT-ROUTE/transitions");
        transitions.GetArrayLength().Should().Be(2);
        transitions[1].GetProperty("from").GetString().Should().Be("build");
        transitions[1].GetProperty("event").GetString().Should().Be(EmitOutcomeStubStep.EmittedEvent);
        transitions[1].GetProperty("to").GetString().Should().Be("test");
    }

    /// <summary>
    /// The slice's one COMPLETION wait: it waits for work that is genuinely in flight to finish, so it
    /// is scaled by <see cref="TestTimeouts.ToFinish"/>. It is not a window asserting something did NOT
    /// happen (those must never be widened), and it measures no domain timing the scenario cares about
    /// -- the statechart this fact walks declares no deadline on any state it visits. The budget covers
    /// a launch through the host queue, the outcome dispatcher's own settle-poll on the terminal write,
    /// and a second transition workflow run under the entity lock; the fast path completes that in well
    /// under a second, so twenty seconds is roughly twenty times the headroom it needs. Twenty rather
    /// than sixty on purpose: unscaled, it sits inside <c>WorkflowsInitializer</c>'s thirty-second
    /// backstop sweep, so what this fact proves is the SUBSCRIBER routing the outcome back, not the
    /// sweep reconciling it later. A scaled CI run does cross that cadence -- the rule says a completion
    /// wait scales, and it is not worth breaking to keep the distinction -- which is why the mutation
    /// check that pins this fact to <c>ActivityLifecycleSubscriber.Subscribe()</c> is run unscaled.
    /// It returns the last state it saw rather than throwing, so a failure names what the entity was
    /// actually stuck on.
    /// </summary>
    private static async Task<string?> PollForState(HttpClient client, string entityId, string expected)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(20));
        string? state = null;

        while (DateTime.UtcNow < deadline)
        {
            var entity = await client.GetFromJsonAsync<JsonElement>($"/v1/entities/{entityId}");
            state = entity.GetProperty("state").GetString();
            if (state == expected) return state;
            await Task.Delay(100);
        }

        return state;
    }

    private static readonly string FeatureChart = File.ReadAllText("fixtures/feature.statechart.json");

    /// <summary>
    /// A one-step activity workflow that completes immediately and emits NOTHING. The step is a zero
    /// delay rather than a step body, because the loader resolves <c>stepType</c> through
    /// <c>IStepTypeRegistry</c> only for the shapes <c>SchemaStepStrategy</c> claims: a <c>delay</c>
    /// step is claimed by <c>DelayStrategy</c> first and never consults the registry, so this stub
    /// needs no step type registered in the host. Its terminal data carries no <c>event</c> member, so
    /// <c>ActivityOutcomeDispatcher</c> dispatches nothing back into the statechart when it completes,
    /// and the entity stays where the walk put it. That silence is what the two non-routing facts
    /// below depend on; the route-back proof uses <see cref="EmitOutcomeStubStep"/> instead.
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

        // The one stub that emits an outcome, for the route-back proof. Hand-built rather than
        // loader-built: see EmitOutcomeStubStep for why a test cannot add a stepType to this host.
        if (registry.GetDefinition(EmittingActivityId, 1) is null)
        {
            registry.RegisterWorkflow(BuildEmittingStub(EmittingActivityId));
        }

        var response = await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "feature-statechart", kind = "Statechart", text = FeatureChart
        });
        response.IsSuccessStatusCode.Should().BeTrue();
    }

    /// <summary>The definition id the route-back proof publishes its own chart under.</summary>
    private const string RoutingChartId = "feature-statechart-routing";

    /// <summary>The activity id whose stub emits an outcome instead of staying silent.</summary>
    private const string EmittingActivityId = "build-emit-wf";

    /// <summary>feature.statechart.json with the build state's activity swapped for the emitting stub.
    /// Derived from the fixture by substitution rather than copied, so a change to the fixture's states
    /// or guards reaches this fact too.</summary>
    private static readonly string FeatureChartWithEmittingBuild =
        FeatureChart.Replace("\"build-wf\"", $"\"{EmittingActivityId}\"");

    /// <summary>A one-step activity workflow whose single step emits <c>build.succeeded</c> into the
    /// instance's terminal data. ErrorBehavior is Terminate for the reason TransitionWorkflow's steps
    /// are: a hand-built step left on workflow-core's default falls into uncapped Retry (ADR-0009).
    /// </summary>
    private static WorkflowDefinition BuildEmittingStub(string id)
    {
        var definition = new WorkflowDefinition
        {
            Id = id,
            Version = 1,
            DataType = typeof(JObject),
        };

        definition.Steps.Add(new WorkflowStep<EmitOutcomeStubStep>
        {
            Id = 0,
            Name = "emit",
            ExternalId = "emit",
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        });

        return definition;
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

/// <summary>
/// The route-back stub's whole body: it writes the <c>event</c> member <c>ActivityOutcomeDispatcher</c>
/// reads off an activity's terminal <c>Data</c>. A raw <see cref="StepBody"/> in a hand-built
/// <see cref="WorkflowDefinition"/>, not a loader-built <c>SchemaStep</c>, because the loader resolves
/// <c>stepType</c> through the host's ONE <c>IStepTypeRegistry</c> singleton, whose map is fixed by
/// <c>WorkflowsModule</c>; registering a second one from a test module would displace the production
/// map and break every loader-built definition in the host. Hand-building sidesteps that entirely --
/// workflow-core constructs a step body it cannot resolve from DI through its parameterless
/// constructor, which this type has.
/// </summary>
internal sealed class EmitOutcomeStubStep : StepBody
{
    /// <summary>The event the stub emits. feature.statechart.json's build state handles it.</summary>
    public const string EmittedEvent = "build.succeeded";

    public override ExecutionResult Run(IStepExecutionContext context)
    {
        // WorkflowActivityLauncher seeds the instance with a JObject (ADR-0003: workflow data is
        // always a JObject), so this merges the outcome at that object's root, which is the shape
        // ActivityOutcomeDispatcher.DispatchCompletion reads.
        var data = (JObject)context.Workflow.Data;
        data["event"] = EmittedEvent;
        return ExecutionResult.Next();
    }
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
