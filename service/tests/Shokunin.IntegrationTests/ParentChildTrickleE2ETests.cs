using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Persistence.FileSystem;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// End-to-end proofs of Tier-1 hierarchy storage/querying and Tier-2 upward state propagation
/// across all three persistence providers (FileSystem, Postgres, Mongo) using the domain-agnostic
/// example definitions under <c>examples/hierarchy/</c> (Application -&gt; Module -&gt; Feature / Bug).
/// </summary>
public abstract class ParentChildTrickleE2ETests
{
    protected abstract Task<(HttpClient Client, IServiceProvider Services)> NewHost();

    private static readonly string ApplicationChart =
        File.ReadAllText(Path.Combine("examples", "hierarchy", "application.statechart.json"));
    private static readonly string ModuleChart =
        File.ReadAllText(Path.Combine("examples", "hierarchy", "module.statechart.json"));
    private static readonly string FeatureChart =
        File.ReadAllText(Path.Combine("examples", "hierarchy", "feature.statechart.json"));
    private static readonly string BugChart =
        File.ReadAllText(Path.Combine("examples", "hierarchy", "bug.statechart.json"));

    private const string GatedParentActivityId = "gated-parent-verify-wf";
    private const string GatedParentChart = """
    {
      "entityType": "gated-container",
      "version": 1,
      "dataSchema": {
        "type": "object",
        "properties": {
          "label": { "type": "string" }
        }
      },
      "initial": "idle",
      "states": {
        "idle": {
          "on": {
            "verify.start": [{ "to": "verifying" }]
          }
        },
        "verifying": {
          "activity": "gated-parent-verify-wf",
          "on": {
            "verify.passed": [{ "to": "verified" }]
          }
        },
        "verified": {
          "on": {
            "child.changed": [
              { "when": "children.byType.bug.active > `0`", "to": "degraded" }
            ]
          }
        },
        "degraded": {}
      }
    }
    """;

    private static async Task PublishHierarchyDefinitions(HttpClient client)
    {
        await PublishChart(client, "example-application", ApplicationChart);
        await PublishChart(client, "example-module", ModuleChart);
        await PublishChart(client, "example-feature", FeatureChart);
        await PublishChart(client, "example-bug", BugChart);
    }

    private static async Task PublishChart(HttpClient client, string id, string text)
    {
        var resp = await client.PostAsJsonAsync("/v1/definitions", new
        {
            id,
            kind = "Statechart",
            text,
        });
        resp.IsSuccessStatusCode.Should().BeTrue(await resp.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> CreateEntity(
        HttpClient client,
        string id,
        string definitionId,
        object data,
        string? parentId = null)
    {
        var resp = await client.PostAsJsonAsync("/v1/entities", new
        {
            id,
            definitionId,
            parentId,
            data,
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Created, await resp.Content.ReadAsStringAsync());
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task SendCommand(
        HttpClient client,
        string entityId,
        string eventType,
        object? payload = null)
    {
        var cmdId = $"cmd-{Guid.NewGuid():N}";
        var resp = await client.PostAsJsonAsync($"/v1/entities/{entityId}/commands", new
        {
            commandId = cmdId,
            @event = eventType,
            payload,
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Accepted, await resp.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> WaitForState(
        HttpClient client,
        string entityId,
        string expectedState,
        TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(timeout ?? TimeSpan.FromSeconds(10));
        JsonElement last = default;
        while (DateTime.UtcNow < deadline)
        {
            var resp = await client.GetAsync($"/v1/entities/{entityId}");
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            last = await resp.Content.ReadFromJsonAsync<JsonElement>();
            if (last.GetProperty("state").GetString() == expectedState)
            {
                return last;
            }

            await Task.Delay(50);
        }

        last.GetProperty("state").GetString().Should().Be(
            expectedState,
            $"entity '{entityId}' did not reach state '{expectedState}' before timeout (last payload: {last})");
        return last;
    }

    [Fact]
    public async Task Feature_and_bug_lifecycle_trickles_up_through_module_to_application()
    {
        var (client, _) = await NewHost();
        await PublishHierarchyDefinitions(client);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var appId = $"app-{suffix}";
        var modAuthId = $"mod-auth-{suffix}";
        var modBillingId = $"mod-billing-{suffix}";
        var featSsoId = $"feat-sso-{suffix}";
        var bugLeakId = $"bug-leak-{suffix}";
        var featInvoicesId = $"feat-inv-{suffix}";

        // 1. Seed Application -> two Modules -> one backlog Feature.
        var app = await CreateEntity(client, appId, "example-application", new { name = "Core Platform" });
        app.GetProperty("parentId").ValueKind.Should().Be(JsonValueKind.Null);
        app.GetProperty("state").GetString().Should().Be("idle");

        var modAuth = await CreateEntity(client, modAuthId, "example-module", new { name = "Auth" }, parentId: appId);
        modAuth.GetProperty("parentId").GetString().Should().Be(appId);
        var modBilling = await CreateEntity(client, modBillingId, "example-module", new { name = "Billing" }, parentId: appId);
        modBilling.GetProperty("parentId").GetString().Should().Be(appId);

        await CreateEntity(client, featSsoId, "example-feature", new { title = "SSO Login" }, parentId: modAuthId);

        // Backlog feature has not started building, so module and application remain idle.
        await Task.Delay(200);
        (await client.GetFromJsonAsync<JsonElement>($"/v1/entities/{modAuthId}"))
            .GetProperty("state").GetString().Should().Be("idle");
        (await client.GetFromJsonAsync<JsonElement>($"/v1/entities/{appId}"))
            .GetProperty("state").GetString().Should().Be("idle");

        // 2. Feature starts building -> trickles up to Module (building) -> Application (building).
        await SendCommand(client, featSsoId, "build.start");
        await WaitForState(client, modAuthId, "building");
        await WaitForState(client, appId, "building");

        // 3. Creating an open Bug under mod-auth triggers OnEntityCreated trickle -> Module (degraded) -> Application (degraded).
        await CreateEntity(
            client,
            bugLeakId,
            "example-bug",
            new { title = "Token leak", severity = "high" },
            parentId: modAuthId);
        await WaitForState(client, modAuthId, "degraded");
        await WaitForState(client, appId, "degraded");

        // Verify live child summary endpoint and parentId / rootOnly queries.
        var summary = await client.GetFromJsonAsync<JsonElement>($"/v1/entities/{modAuthId}/children/summary");
        summary.GetProperty("total").GetInt32().Should().Be(2);
        summary.GetProperty("active").GetInt32().Should().Be(2);
        summary.GetProperty("byType").GetProperty("bug").GetProperty("active").GetInt32().Should().Be(1);
        summary.GetProperty("byType").GetProperty("feature").GetProperty("byState").GetProperty("building").GetInt32().Should().Be(1);

        var modChildren = await client.GetFromJsonAsync<JsonElement>($"/v1/entities?parentId={modAuthId}&sort=id&order=asc");
        modChildren.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString())
            .Should().Equal(bugLeakId, featSsoId);

        var appChildren = await client.GetFromJsonAsync<JsonElement>($"/v1/entities?parentId={appId}&sort=id&order=asc");
        appChildren.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString())
            .Should().Equal(modAuthId, modBillingId);

        var roots = await client.GetFromJsonAsync<JsonElement>($"/v1/entities?rootOnly=true&type=application");
        roots.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString())
            .Should().Contain(appId)
            .And.NotContain(modAuthId)
            .And.NotContain(featSsoId);

        // 4. Close the Bug while the Feature is still building -> Module and Application recover to building.
        await SendCommand(client, bugLeakId, "fix.start");
        await SendCommand(client, bugLeakId, "fix.verified");
        await WaitForState(client, modAuthId, "building");
        await WaitForState(client, appId, "building");

        // 5. Complete the Feature -> Module becomes ready -> Application becomes ready.
        await SendCommand(client, featSsoId, "build.passed");
        await SendCommand(client, featSsoId, "feature.complete");
        await WaitForState(client, modAuthId, "ready");
        await WaitForState(client, appId, "ready");

        // 6. Application can execute its own children-guarded domain command (app.deploy -> deployed).
        await SendCommand(client, appId, "app.deploy");
        var deployedApp = await WaitForState(client, appId, "deployed");

        // Verify parent entity.Data was never polluted by child propagation.
        deployedApp.GetProperty("data").EnumerateObject().Select(p => p.Name)
            .Should().Equal("name");
        deployedApp.GetProperty("data").GetProperty("name").GetString().Should().Be("Core Platform");

        // 7. Perpetual container re-entry: new feature starts in mod-billing -> mod-billing (building) -> app (building).
        await CreateEntity(client, featInvoicesId, "example-feature", new { title = "Invoices" }, parentId: modBillingId);
        await SendCommand(client, featInvoicesId, "build.start");
        await WaitForState(client, modBillingId, "building");
        await WaitForState(client, appId, "building");
    }

    [Fact]
    public async Task Concurrent_child_completions_coalesce_and_converge_without_lost_updates()
    {
        var (client, _) = await NewHost();
        await PublishHierarchyDefinitions(client);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var appId = $"app-burst-{suffix}";
        var modId = $"mod-burst-{suffix}";
        var featureIds = Enumerable.Range(1, 6).Select(i => $"feat-burst-{i}-{suffix}").ToArray();

        await CreateEntity(client, appId, "example-application", new { name = "Burst App" });
        await CreateEntity(client, modId, "example-module", new { name = "Burst Mod" }, parentId: appId);

        foreach (var featId in featureIds)
        {
            await CreateEntity(client, featId, "example-feature", new { title = featId }, parentId: modId);
            await SendCommand(client, featId, "build.start");
        }

        await WaitForState(client, modId, "building");
        await WaitForState(client, appId, "building");

        // Complete all 6 features concurrently to exercise coalesced parent notifications under load.
        await Task.WhenAll(featureIds.Select(async featId =>
        {
            await SendCommand(client, featId, "build.passed");
            await SendCommand(client, featId, "feature.complete");
        }));

        await WaitForState(client, modId, "ready");
        await WaitForState(client, appId, "ready");

        var summary = await client.GetFromJsonAsync<JsonElement>($"/v1/entities/{modId}/children/summary");
        summary.GetProperty("total").GetInt32().Should().Be(6);
        summary.GetProperty("active").GetInt32().Should().Be(0);
        summary.GetProperty("byStatus").GetProperty("completed").GetInt32().Should().Be(6);
    }

    [Fact]
    public async Task Hierarchy_validation_and_reserved_child_events_are_enforced_over_http()
    {
        var (client, _) = await NewHost();
        await PublishHierarchyDefinitions(client);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var appId = $"app-val-{suffix}";
        await CreateEntity(client, appId, "example-application", new { name = "Validation App" });

        // Unknown parent -> 404.
        var missingParent = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = $"mod-orphan-{suffix}",
            definitionId = "example-module",
            parentId = "does-not-exist",
            data = new { name = "Orphan" },
        });
        missingParent.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Self-parent -> 400.
        var selfParentId = $"mod-self-{suffix}";
        var selfParent = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = selfParentId,
            definitionId = "example-module",
            parentId = selfParentId,
            data = new { name = "Self" },
        });
        selfParent.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Forged child.* event over HTTP -> 400.
        var forged = await client.PostAsJsonAsync($"/v1/entities/{appId}/commands", new
        {
            commandId = $"cmd-forged-{suffix}",
            @event = "child.changed",
        });
        forged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await forged.Content.ReadAsStringAsync()).Should().Contain("child.");

        // Combining parentId and rootOnly=true -> 400.
        var badFilter = await client.GetAsync($"/v1/entities?parentId={appId}&rootOnly=true");
        badFilter.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Children summary for unknown entity -> 404.
        var missingSummary = await client.GetAsync("/v1/entities/no-such-parent/children/summary");
        missingSummary.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Child_change_arriving_while_parent_is_InProgress_re_evaluates_once_parent_settles()
    {
        var (client, services) = await NewHost();
        await PublishChart(client, "example-bug", BugChart);
        await PublishChart(client, "gated-parent-chart", GatedParentChart);
        RegisterGatedParentWorkflow(services);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var parentId = $"gated-parent-{suffix}";
        var bugId = $"gated-bug-{suffix}";
        var gate = GatedParentVerifyStep.Arm(parentId);

        try
        {
            await CreateEntity(client, parentId, "gated-parent-chart", new { label = "release-gate" });
            await SendCommand(client, parentId, "verify.start");
            await WaitForState(client, parentId, "verifying");

            // Wait until the parent's activity workflow is genuinely running (InProgress).
            var entered = await gate.Entered.Task.WaitAsync(TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));
            entered.Should().BeTrue();

            // Create an open bug child while the parent is InProgress in a state without child.changed.
            await CreateEntity(client, bugId, "example-bug", new { title = "Race bug" }, parentId: parentId);
            await Task.Delay(250);

            // Parent is still verifying while activity runs.
            var mid = await client.GetFromJsonAsync<JsonElement>($"/v1/entities/{parentId}");
            mid.GetProperty("state").GetString().Should().Be("verifying");

            // Release the parent's activity so it transitions verifying -> verified; the deferred
            // child.changed notification must immediately re-evaluate and move parent -> degraded.
            gate.Release.TrySetResult(true);
            await WaitForState(client, parentId, "degraded");
        }
        finally
        {
            gate.Release.TrySetResult(true);
            GatedParentVerifyStep.Clear(parentId);
        }
    }

    private static void RegisterGatedParentWorkflow(IServiceProvider services)
    {
        var registry = services.GetRequiredService<IWorkflowRegistry>();
        if (registry.GetDefinition(GatedParentActivityId, 1) is null)
        {
            var def = new WorkflowDefinition
            {
                Id = GatedParentActivityId,
                Version = 1,
                DataType = typeof(JsonObject),
            };
            def.Steps.Add(new WorkflowStep<GatedParentVerifyStep>
            {
                Id = 0,
                Name = "verify",
                ExternalId = "verify",
                ErrorBehavior = WorkflowErrorHandling.Terminate,
            });
            registry.RegisterWorkflow(def);
        }
    }

    internal sealed class GateHandle
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class GatedParentVerifyStep : StepBodyAsync
    {
        private static readonly ConcurrentDictionary<string, GateHandle> Gates = new(StringComparer.Ordinal);

        public static GateHandle Arm(string entityId)
        {
            var handle = new GateHandle();
            Gates[entityId] = handle;
            return handle;
        }

        public static void Clear(string entityId) => Gates.TryRemove(entityId, out _);

        public override async Task<ExecutionResult> RunAsync(IStepExecutionContext context)
        {
            var data = (JsonObject)context.Workflow.Data;
            var entityId = data["entityId"]?.GetValue<string>() ?? "";
            if (Gates.TryGetValue(entityId, out var gate))
            {
                gate.Entered.TrySetResult(true);
                await gate.Release.Task.ConfigureAwait(false);
            }

            data["event"] = "verify.passed";
            return ExecutionResult.Next();
        }
    }
}

public sealed class FileSystemParentChildTrickleE2ETests : ParentChildTrickleE2ETests, IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shokunin_fs_hierarchy_{Guid.NewGuid():N}");
    private FileSystemAppFactory? _factory;

    public async Task InitializeAsync()
    {
        _factory = new FileSystemAppFactory(_root);
        await _factory.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    protected override Task<(HttpClient, IServiceProvider)> NewHost() =>
        Task.FromResult((_factory!.CreateAuthenticatedClient(), _factory.Services));

    [Fact]
    public async Task Startup_reconciliation_recovers_missed_parent_trickle_across_host_restart()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"shokunin_fs_hierarchy_rec_{Guid.NewGuid():N}");
        var appChart = File.ReadAllText(Path.Combine("examples", "hierarchy", "application.statechart.json"));
        var modChart = File.ReadAllText(Path.Combine("examples", "hierarchy", "module.statechart.json"));
        var featChart = File.ReadAllText(Path.Combine("examples", "hierarchy", "feature.statechart.json"));

        try
        {
            // Host 1: publish definitions and seed Application -> Module -> backlog Feature (all idle).
            var host1 = new FileSystemAppFactory(dataRoot);
            await host1.InitializeAsync();
            try
            {
                var c1 = host1.CreateAuthenticatedClient();
                (await c1.PostAsJsonAsync("/v1/definitions", new { id = "example-application", kind = "Statechart", text = appChart })).IsSuccessStatusCode.Should().BeTrue();
                (await c1.PostAsJsonAsync("/v1/definitions", new { id = "example-module", kind = "Statechart", text = modChart })).IsSuccessStatusCode.Should().BeTrue();
                (await c1.PostAsJsonAsync("/v1/definitions", new { id = "example-feature", kind = "Statechart", text = featChart })).IsSuccessStatusCode.Should().BeTrue();

                (await c1.PostAsJsonAsync("/v1/entities", new { id = "app-rec", definitionId = "example-application", data = new { name = "Rec" } })).StatusCode.Should().Be(HttpStatusCode.Created);
                (await c1.PostAsJsonAsync("/v1/entities", new { id = "mod-rec", definitionId = "example-module", parentId = "app-rec", data = new { name = "Mod" } })).StatusCode.Should().Be(HttpStatusCode.Created);
                (await c1.PostAsJsonAsync("/v1/entities", new { id = "feat-rec", definitionId = "example-feature", parentId = "mod-rec", data = new { title = "Feat" } })).StatusCode.Should().Be(HttpStatusCode.Created);
            }
            finally
            {
                await host1.DisposeAsync();
            }

            // Simulate a crash immediately after feat-rec committed its transition to `building`,
            // before ParentNotificationCoordinator could notify mod-rec or app-rec.
            var rawStore = new FileSystemEntityStore(Path.Combine(dataRoot, "entities"));
            var feat = rawStore.Load("feat-rec")!;
            feat.State = "building";
            rawStore.SaveWithLog(
                feat,
                new TransitionRecord(PseudoKey.New(), "feat-rec", feat.Seq, "backlog", "build.start", null, "building", null, DateTimeOffset.UtcNow));

            // Host 2 boots on the same folder: ShokuninRuntimeHostedService runs
            // ParentNotificationCoordinator.ReconcileParentsAsync and heals mod-rec + app-rec.
            var host2 = new FileSystemAppFactory(dataRoot);
            await host2.InitializeAsync();
            try
            {
                var c2 = host2.CreateAuthenticatedClient();
                var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(10));
                while (DateTime.UtcNow < deadline)
                {
                    var mod = await c2.GetFromJsonAsync<JsonElement>("/v1/entities/mod-rec");
                    var app = await c2.GetFromJsonAsync<JsonElement>("/v1/entities/app-rec");
                    if (mod.GetProperty("state").GetString() == "building"
                        && app.GetProperty("state").GetString() == "building")
                    {
                        break;
                    }

                    await Task.Delay(50);
                }

                (await c2.GetFromJsonAsync<JsonElement>("/v1/entities/mod-rec"))
                    .GetProperty("state").GetString().Should().Be("building");
                (await c2.GetFromJsonAsync<JsonElement>("/v1/entities/app-rec"))
                    .GetProperty("state").GetString().Should().Be("building");
            }
            finally
            {
                await host2.DisposeAsync();
            }
        }
        finally
        {
            if (Directory.Exists(dataRoot))
            {
                Directory.Delete(dataRoot, recursive: true);
            }
        }
    }
}

[Collection(KeycloakCollection.Name)]
public class PostgresParentChildTrickleE2ETests(KeycloakFixture keycloak) : ParentChildTrickleE2ETests, IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    protected override async Task<(HttpClient, IServiceProvider)> NewHost() =>
        (_factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All)), _factory.Services);
}

[Collection(KeycloakCollection.Name)]
public class MongoParentChildTrickleE2ETests(KeycloakFixture keycloak) : ParentChildTrickleE2ETests, IAsyncLifetime
{
    private readonly MongoAppFactory _factory = new() { Authority = keycloak.Authority };

    public Task InitializeAsync() => _factory.InitializeAsync();

    public Task DisposeAsync() => _factory.DisposeAsync();

    protected override async Task<(HttpClient, IServiceProvider)> NewHost() =>
        (_factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All)), _factory.Services);
}
