using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.SharedKernel;
using Shokunin.TestSupport;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// End-to-end HTTP proofs for Issue #72 item 4 across all three persistence providers (FileSystem,
/// Postgres, Mongo): commands arriving while an activity is in flight whose event is unhandled in
/// the current state are held as <c>pending</c> (never dropped), tolerate idempotent retries under
/// the same <c>commandId</c>, drain automatically in FIFO order once the entity settles (carrying
/// payload and actor attribution), and resolve <c>dropped_unhandled</c> if still unhandled once the
/// entity settles.
/// </summary>
public abstract class DeferredCommandIntakeTests
{
    protected abstract Task<(HttpClient Client, IServiceProvider Services)> NewHost();

    protected virtual string ExpectedActor => "svc:shokunin-svc";

    private const string ChartId = "deferred-lock-chart";
    private const string GatedActivityId = "gated-grant-wf";
    private const string GatedLockChart = """
    {
      "entityType": "repo-lock",
      "version": 1,
      "dataSchema": {
        "type": "object",
        "properties": {
          "holder": { "type": "string" },
          "note":   { "type": "string" }
        }
      },
      "initial": "idle",
      "states": {
        "idle": {
          "on": {
            "lock.claim": [ { "to": "granting" } ]
          }
        },
        "granting": {
          "activity": "gated-grant-wf",
          "on": {
            "grant.done": [ { "to": "held" } ]
          }
        },
        "held": {
          "on": {
            "lock.release": [ { "to": "idle" } ],
            "lock.note":    [ { "to": "done" } ]
          }
        },
        "done": { "terminal": true }
      }
    }
    """;

    private static async Task SetupChartAndGatedActivity(HttpClient client, IServiceProvider services)
    {
        var registry = services.GetRequiredService<IWorkflowRegistry>();
        if (registry.GetDefinition(GatedActivityId, 1) is null)
        {
            var definition = new WorkflowDefinition
            {
                Id = GatedActivityId,
                Version = 1,
                DataType = typeof(JsonObject),
            };
            definition.Steps.Add(new WorkflowStep<GatedGrantStep>
            {
                Id = 0,
                Name = "grant",
                ExternalId = "grant",
                ErrorBehavior = WorkflowErrorHandling.Terminate,
            });
            registry.RegisterWorkflow(definition);
        }

        var pub = await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = ChartId,
            kind = "Statechart",
            text = GatedLockChart,
        });
        pub.IsSuccessStatusCode.Should().BeTrue();
    }

    private static async Task CreateLockEntity(HttpClient client, string id)
    {
        var res = await client.PostAsJsonAsync("/v1/entities", new
        {
            id,
            definitionId = ChartId,
            data = new { holder = "none" },
        });
        res.IsSuccessStatusCode.Should().BeTrue();
    }

    private static Task<HttpResponseMessage> Submit(
        HttpClient client, string entityId, string commandId, string @event, object? payload = null) =>
        client.PostAsJsonAsync($"/v1/entities/{entityId}/commands", new { commandId, @event, payload });

    [Fact]
    public async Task Command_arriving_while_activity_is_in_flight_is_held_pending_and_applied_once_settled()
    {
        var (client, services) = await NewHost();
        await SetupChartAndGatedActivity(client, services);

        var entityId = "LOCK-" + Guid.NewGuid().ToString("N")[..8];
        var gate = GatedGrantStep.ArmGate(entityId);
        await CreateLockEntity(client, entityId);

        try
        {
            // Enter "granting" (activity in flight, blocked on gate).
            var claim = await Submit(client, entityId, $"cmd-claim-{entityId}", "lock.claim", new { holder = "alice" });
            claim.StatusCode.Should().Be(HttpStatusCode.Accepted);
            await gate.Entered.Task.WaitAsync(TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));

            // Submit "lock.note" while "granting" is InProgress ("granting" does NOT handle "lock.note").
            var deferred = await Submit(
                client, entityId, $"cmd-note-{entityId}", "lock.note", new { note = "queued-while-busy" });
            deferred.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var deferredBody = await deferred.Content.ReadFromJsonAsync<JsonElement>();
            deferredBody.GetProperty("status").GetString().Should().Be("pending");

            // Resending the exact same commandId while still InProgress stays "pending" (never Error or dropped).
            var retry = await Submit(
                client, entityId, $"cmd-note-{entityId}", "lock.note", new { note = "queued-while-busy" });
            retry.StatusCode.Should().Be(HttpStatusCode.Accepted);
            (await retry.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("status").GetString().Should().Be("pending");

            // Release the in-flight activity -> transitions granting -> held, which drains "lock.note" -> done!
            gate.Release.TrySetResult();

            var settledCmd = await PollCommandTerminal(client, $"cmd-note-{entityId}");
            settledCmd.GetProperty("status").GetString().Should().Be("applied");

            var entity = await client.GetFromJsonAsync<JsonElement>($"/v1/entities/{entityId}");
            entity.GetProperty("state").GetString().Should().Be("done");
            entity.GetProperty("status").GetString().Should().Be("Completed");
            entity.GetProperty("data").GetProperty("note").GetString().Should().Be("queued-while-busy");

            var transitions = await client.GetFromJsonAsync<JsonElement>($"/v1/entities/{entityId}/transitions");
            transitions[2].GetProperty("event").GetString().Should().Be("lock.note");
            transitions[2].GetProperty("by").GetString().Should().Be(ExpectedActor);
        }
        finally
        {
            gate.Release.TrySetResult();
            GatedGrantStep.Cleanup(entityId);
        }
    }

    [Fact]
    public async Task Deferred_command_still_unhandled_after_entity_settles_resolves_dropped_unhandled()
    {
        var (client, services) = await NewHost();
        await SetupChartAndGatedActivity(client, services);

        var entityId = "LOCK-DROP-" + Guid.NewGuid().ToString("N")[..8];
        var gate = GatedGrantStep.ArmGate(entityId);
        await CreateLockEntity(client, entityId);

        try
        {
            await Submit(client, entityId, $"cmd-claim-{entityId}", "lock.claim");
            await gate.Entered.Task.WaitAsync(TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));

            // Submit an event neither "granting" nor "held" handles.
            var submitted = await Submit(client, entityId, $"cmd-unknown-{entityId}", "never.handled");
            submitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
            (await submitted.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("status").GetString().Should().Be("pending");

            // Release activity -> entity settles in "held" (WaitingOnHuman) -> deferred command drains and drops.
            gate.Release.TrySetResult();

            var resolved = await PollCommandTerminal(client, $"cmd-unknown-{entityId}");
            resolved.GetProperty("status").GetString().Should().Be("dropped_unhandled");
            resolved.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            gate.Release.TrySetResult();
            GatedGrantStep.Cleanup(entityId);
        }
    }

    [Fact]
    public async Task Multiple_deferred_commands_drain_in_FIFO_order_across_intermediate_activities()
    {
        var (client, services) = await NewHost();
        await SetupChartAndGatedActivity(client, services);

        var entityId = "LOCK-FIFO-" + Guid.NewGuid().ToString("N")[..8];
        var gate1 = GatedGrantStep.ArmGate(entityId);
        await CreateLockEntity(client, entityId);

        try
        {
            // Move into granting (gate1 blocks).
            await Submit(client, entityId, $"cmd-0-{entityId}", "lock.claim", new { holder = "first" });
            await gate1.Entered.Task.WaitAsync(TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));

            // Queue two commands while busy:
            //   1) lock.release (held -> idle)
            //   2) lock.claim   (idle -> granting -> held, holder = "second")
            // Ensure distinct CreatedUtc order.
            var c1 = await Submit(client, entityId, $"cmd-1-release-{entityId}", "lock.release");
            (await c1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("pending");

            await Task.Delay(25);
            var c2 = await Submit(client, entityId, $"cmd-2-claim-{entityId}", "lock.claim", new { holder = "second" });
            (await c2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("pending");

            // Release gate1 -> granting -> held -> drains cmd-1 (held -> idle) -> drains cmd-2 (idle -> granting -> held).
            GatedGrantStep.Cleanup(entityId); // allow second granting run to proceed immediately
            gate1.Release.TrySetResult();

            var r1 = await PollCommandTerminal(client, $"cmd-1-release-{entityId}");
            var r2 = await PollCommandTerminal(client, $"cmd-2-claim-{entityId}");
            r1.GetProperty("status").GetString().Should().Be("applied");
            r2.GetProperty("status").GetString().Should().Be("applied");

            // Wait until second granting activity completes into "held".
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(10));
            JsonElement entity = default;
            while (DateTime.UtcNow < deadline)
            {
                entity = await client.GetFromJsonAsync<JsonElement>($"/v1/entities/{entityId}");
                if (entity.GetProperty("state").GetString() == "held"
                    && entity.GetProperty("data").GetProperty("holder").GetString() == "second")
                {
                    break;
                }

                await Task.Delay(50);
            }

            entity.GetProperty("state").GetString().Should().Be("held");
            entity.GetProperty("data").GetProperty("holder").GetString().Should().Be("second");
        }
        finally
        {
            gate1.Release.TrySetResult();
            GatedGrantStep.Cleanup(entityId);
        }
    }

    private static async Task<JsonElement> PollCommandTerminal(HttpClient client, string commandId)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(15));
        JsonElement last = default;
        while (DateTime.UtcNow < deadline)
        {
            last = await client.GetFromJsonAsync<JsonElement>($"/v1/commands/{commandId}");
            if (last.GetProperty("status").GetString() != "pending")
            {
                return last;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"Command '{commandId}' remained pending past timeout. Last payload: {last}");
    }
}

internal sealed class GatedGrantStep : StepBodyAsync
{
    private static readonly ConcurrentDictionary<string, Gate> Gates = new(StringComparer.Ordinal);

    internal sealed class Gate
    {
        public bool ParkWithSleep { get; init; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static Gate ArmGate(string entityId, bool parkWithSleep = false)
    {
        var gate = new Gate { ParkWithSleep = parkWithSleep };
        Gates[entityId] = gate;
        return gate;
    }

    public static void Cleanup(string entityId) => Gates.TryRemove(entityId, out _);

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        var data = (JsonObject)context.Workflow.Data;
        var entityId = data["entityId"]!.GetValue<string>();
        if (Gates.TryGetValue(entityId, out var gate))
        {
            gate.Entered.TrySetResult();
            if (gate.ParkWithSleep)
            {
                return ExecutionResult.Sleep(TimeSpan.FromHours(1), null);
            }

            await gate.Release.Task.ConfigureAwait(false);
        }

        data["event"] = "grant.done";
        return ExecutionResult.Next();
    }
}

public class FileSystemDeferredCommandIntakeTests : DeferredCommandIntakeTests, IAsyncLifetime
{
    private readonly FileSystemAppFactory _factory = new();

    public Task InitializeAsync() => _factory.InitializeAsync();

    public Task DisposeAsync() => _factory.DisposeAsync();

    protected override string ExpectedActor => "user:local";

    protected override Task<(HttpClient, IServiceProvider)> NewHost() =>
        Task.FromResult((_factory.CreateAuthenticatedClient(), _factory.Services));

    [Fact]
    public async Task Deferred_command_persisted_before_host_restart_drains_automatically_on_next_boot()
    {
        var dataRoot = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "shokunin-deferred-restart-" + Guid.NewGuid().ToString("N"));
        try
        {
            var entityId = "LOCK-RESTART-" + Guid.NewGuid().ToString("N")[..8];
            var commandId = $"cmd-restart-{entityId}";

            // Host 1 creates the entity, enters "granting" (parked via Sleep so WorkflowCore stops
            // cleanly without terminating the step), and accepts a deferred command.
            var gate = GatedGrantStep.ArmGate(entityId, parkWithSleep: true);
            var host1 = new FileSystemAppFactory(dataRoot)
            {
                BeforeStart = RegisterGatedWorkflow,
            };
            try
            {
                await host1.InitializeAsync();
                var client1 = host1.CreateAuthenticatedClient();

                (await client1.PostAsJsonAsync("/v1/definitions", new
                {
                    id = "deferred-restart-chart",
                    kind = "Statechart",
                    text = """
                    {
                      "entityType": "repo-lock",
                      "version": 1,
                      "initial": "idle",
                      "states": {
                        "idle": { "on": { "lock.claim": [ { "to": "granting" } ] } },
                        "granting": { "activity": "gated-grant-wf", "on": { "grant.done": [ { "to": "held" } ] } },
                        "held": { "on": { "lock.note": [ { "to": "done" } ] } },
                        "done": { "terminal": true }
                      }
                    }
                    """,
                })).IsSuccessStatusCode.Should().BeTrue();

                (await client1.PostAsJsonAsync("/v1/entities", new
                {
                    id = entityId,
                    definitionId = "deferred-restart-chart",
                    data = new { holder = "none" },
                })).IsSuccessStatusCode.Should().BeTrue();

                (await client1.PostAsJsonAsync($"/v1/entities/{entityId}/commands", new
                {
                    commandId = $"cmd-claim-{entityId}",
                    @event = "lock.claim",
                })).StatusCode.Should().Be(HttpStatusCode.Accepted);

                await gate.Entered.Task.WaitAsync(TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));

                var deferredRes = await client1.PostAsJsonAsync($"/v1/entities/{entityId}/commands", new
                {
                    commandId,
                    @event = "lock.note",
                    payload = new { note = "survived-restart" },
                });
                deferredRes.StatusCode.Should().Be(HttpStatusCode.Accepted);
                (await deferredRes.Content.ReadFromJsonAsync<JsonElement>())
                    .GetProperty("status").GetString().Should().Be("pending");
            }
            finally
            {
                // Stop Host 1 cleanly while the activity is parked (dropping in-memory WorkflowCore state).
                await host1.DisposeAsync();
            }

            GatedGrantStep.Cleanup(entityId);

            // Host 2 boots on the same folder: ShokuninRuntimeHostedService automatically runs
            // ActivityStartupRecovery (relaunching gated-grant-wf -> held) and DeferredCommandDrainer
            // (draining the persisted deferred command -> done).
            var host2 = new FileSystemAppFactory(dataRoot)
            {
                BeforeStart = RegisterGatedWorkflow,
            };
            try
            {
                await host2.InitializeAsync();
                var client2 = host2.CreateAuthenticatedClient();

                var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(15));
                JsonElement cmd = default;
                while (DateTime.UtcNow < deadline)
                {
                    cmd = await client2.GetFromJsonAsync<JsonElement>($"/v1/commands/{commandId}");
                    if (cmd.GetProperty("status").GetString() != "pending")
                    {
                        break;
                    }

                    await Task.Delay(50);
                }

                cmd.GetProperty("status").GetString().Should().Be("applied");

                var entity = await client2.GetFromJsonAsync<JsonElement>($"/v1/entities/{entityId}");
                entity.GetProperty("state").GetString().Should().Be("done");
                entity.GetProperty("data").GetProperty("note").GetString().Should().Be("survived-restart");
            }
            finally
            {
                await host2.DisposeAsync();
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(dataRoot))
            {
                System.IO.Directory.Delete(dataRoot, recursive: true);
            }
        }
    }

    private static void RegisterGatedWorkflow(IServiceProvider services)
    {
        var registry = services.GetRequiredService<IWorkflowRegistry>();
        if (registry.GetDefinition("gated-grant-wf", 1) is null)
        {
            var def = new WorkflowDefinition
            {
                Id = "gated-grant-wf",
                Version = 1,
                DataType = typeof(JsonObject),
            };
            def.Steps.Add(new WorkflowStep<GatedGrantStep>
            {
                Id = 0,
                Name = "grant",
                ExternalId = "grant",
                ErrorBehavior = WorkflowErrorHandling.Terminate,
            });
            registry.RegisterWorkflow(def);
        }
    }
}

[Collection(KeycloakCollection.Name)]
public class PostgresDeferredCommandIntakeTests(KeycloakFixture keycloak) : DeferredCommandIntakeTests, IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    protected override async Task<(HttpClient, IServiceProvider)> NewHost() =>
        (_factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All)), _factory.Services);
}

[Collection(KeycloakCollection.Name)]
public class MongoDeferredCommandIntakeTests(KeycloakFixture keycloak) : DeferredCommandIntakeTests, IAsyncLifetime
{
    private readonly MongoAppFactory _factory = new() { Authority = keycloak.Authority };

    public Task InitializeAsync() => _factory.InitializeAsync();

    public Task DisposeAsync() => _factory.DisposeAsync();

    protected override async Task<(HttpClient, IServiceProvider)> NewHost() =>
        (_factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All)), _factory.Services);
}
