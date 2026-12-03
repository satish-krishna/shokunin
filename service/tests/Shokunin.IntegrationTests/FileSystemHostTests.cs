using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shokunin.Host;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.FileSystem;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.FileSystem;
using Shokunin.Persistence.FileSystem;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// End-to-end acceptance tests for <see cref="PersistenceProvider.FileSystem"/> and loopback-only
/// local token authorization in <c>Shokunin.Host</c> (issue #69): zero Postgres, zero Mongo, zero
/// Keycloak.
/// </summary>
public sealed class FileSystemHostTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shokunin_fs_accept_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Host_boots_on_FileSystem_with_local_auth_without_databases_or_Keycloak()
    {
        var factory = new FileSystemAppFactory(_root);
        await factory.InitializeAsync();
        try
        {
            var anonymousClient = factory.CreateClient();
            var live = await anonymousClient.GetAsync("/health/live");
            live.StatusCode.Should().Be(HttpStatusCode.OK);

            using var scope = factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<IEntityStore>().Should().BeOfType<FileSystemEntityStore>();
            scope.ServiceProvider.GetRequiredService<IEntityQuery>().Should().BeOfType<FileSystemEntityQuery>();
            scope.ServiceProvider.GetRequiredService<IDefinitionStore>().Should().BeOfType<FileSystemDefinitionStore>();
            scope.ServiceProvider.GetRequiredService<ICommandStore>().Should().BeOfType<FileSystemCommandStore>();
            scope.ServiceProvider.GetRequiredService<IEntityLock>().Should().BeOfType<InProcessEntityLock>();
            scope.ServiceProvider.GetRequiredService<ICurrentUser>().GetType().Name.Should().Be("LocalCurrentUser");

            Directory.Exists(Path.Combine(_root, "entities")).Should().BeTrue();
            Directory.Exists(Path.Combine(_root, "definitions")).Should().BeTrue();
            Directory.Exists(Path.Combine(_root, "commands")).Should().BeTrue();
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task Local_auth_enforces_bearer_token_and_surfaces_actor()
    {
        var factory = new FileSystemAppFactory(_root)
        {
            LocalToken = "per-launch-secret-token",
            LocalActor = "user:desktop-owner",
        };
        await factory.InitializeAsync();
        try
        {
            var anonymous = factory.CreateClient();
            (await anonymous.GetAsync("/v1/entities")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            var wrongToken = factory.CreateAuthenticatedClient("wrong-token");
            (await wrongToken.GetAsync("/v1/entities")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            var valid = factory.CreateAuthenticatedClient();
            (await valid.GetAsync("/v1/entities")).StatusCode.Should().Be(HttpStatusCode.OK);

            var echoRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/__test/echo")
            {
                Content = JsonContent.Create(new { name = "ping" }),
            };
            echoRequest.Headers.Add("X-Shokunin-Actor", "user:mallory");

            var echoResponse = await valid.SendAsync(echoRequest);
            echoResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var echoBody = await echoResponse.Content.ReadFromJsonAsync<JsonElement>();
            echoBody.GetProperty("actor").GetString().Should().Be("user:desktop-owner");
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public void Local_auth_throws_when_LocalToken_is_missing_or_blank()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Security:Mode"] = "Local";
        builder.Configuration["Security:LocalToken"] = "";

        var act = () => HostComposition.ConfigureServices(
            builder,
            new PersistenceSelection(PersistenceProvider.FileSystem, _root, null));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Security:LocalToken*");
    }

    [Fact]
    public void Unsupported_security_mode_throws_at_startup()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Security:Mode"] = "None";

        var act = () => HostComposition.ConfigureServices(
            builder,
            new PersistenceSelection(PersistenceProvider.FileSystem, _root, null));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Security:Mode*");
    }

    [Theory]
    [InlineData("http://0.0.0.0:5000")]
    [InlineData("http://[::]:5000")]
    [InlineData("http://*:5000")]
    [InlineData("http://+:5000")]
    [InlineData("http://192.168.1.25:5000")]
    [InlineData("https://example.com:5001")]
    public void Local_auth_refuses_non_loopback_urls_in_configuration(string nonLoopbackUrl)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Security:Mode"] = "Local";
        builder.Configuration["Security:LocalToken"] = "secret-token";
        builder.Configuration["urls"] = nonLoopbackUrl;

        var act = () => HostComposition.ConfigureServices(
            builder,
            new PersistenceSelection(PersistenceProvider.FileSystem, _root, null));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*non-loopback*");
    }

    [Theory]
    [InlineData("http_ports", "5000")]
    [InlineData("https_ports", "5001")]
    public void Local_auth_refuses_ports_configuration_that_binds_all_interfaces(string key, string value)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Security:Mode"] = "Local";
        builder.Configuration["Security:LocalToken"] = "secret-token";
        builder.Configuration[key] = value;

        var act = () => HostComposition.ConfigureServices(
            builder,
            new PersistenceSelection(PersistenceProvider.FileSystem, _root, null));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*HTTP_PORTS*");
    }

    [Fact]
    public void Local_auth_refuses_non_loopback_Kestrel_endpoint_in_configuration()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Security:Mode"] = "Local";
        builder.Configuration["Security:LocalToken"] = "secret-token";
        builder.Configuration["Kestrel:Endpoints:Http:Url"] = "http://0.0.0.0:5000";

        var act = () => HostComposition.ConfigureServices(
            builder,
            new PersistenceSelection(PersistenceProvider.FileSystem, _root, null));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*non-loopback*");
    }

    [Fact]
    public async Task Local_auth_refuses_non_loopback_app_Urls_in_ConfigurePipeline()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders().AddConsole().AddDebug();
        builder.Configuration["Security:Mode"] = "Local";
        builder.Configuration["Security:LocalToken"] = "secret-token";

        var selection = new PersistenceSelection(PersistenceProvider.FileSystem, _root, null);
        HostComposition.ConfigureServices(builder, selection);

        await using var app = builder.Build();
        await HostComposition.InitializeSchema(app, selection);
        app.Urls.Add("http://0.0.0.0:5000");

        var act = () => HostComposition.ConfigurePipeline(app);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*non-loopback*");
    }

    [Fact]
    public async Task Local_auth_refuses_programmatic_Kestrel_ListenAnyIP_at_startup()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders().AddConsole().AddDebug();
        builder.WebHost.ConfigureKestrel(o => o.ListenAnyIP(0));
        builder.Configuration["Security:Mode"] = "Local";
        builder.Configuration["Security:LocalToken"] = "secret-token";

        var selection = new PersistenceSelection(PersistenceProvider.FileSystem, _root, null);
        HostComposition.ConfigureServices(builder, selection);

        await using var app = builder.Build();
        await HostComposition.InitializeSchema(app, selection);
        HostComposition.ConfigurePipeline(app);

        var act = async () => await app.StartAsync();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*non-loopback*");

        try
        {
            await app.StopAsync();
        }
        catch (AggregateException)
        {
            // Ignore known workflow-core Stop() teardown race if StartAsync partially started services.
        }
    }

    [Fact]
    public async Task Local_auth_serves_over_real_Kestrel_loopback_socket()
    {
        const string token = "kestrel-loopback-launch-token";
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders().AddConsole().AddDebug();
        builder.Configuration["Security:Mode"] = "Local";
        builder.Configuration["Security:LocalToken"] = token;
        builder.Configuration["urls"] = "http://127.0.0.1:0";

        var selection = new PersistenceSelection(PersistenceProvider.FileSystem, _root, null);
        HostComposition.ConfigureServices(builder, selection);

        await using var app = builder.Build();
        await HostComposition.InitializeSchema(app, selection);
        HostComposition.ConfigurePipeline(app);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.Single();

            using var http = new HttpClient { BaseAddress = new Uri(address) };

            (await http.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await http.GetAsync("/v1/entities")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            (await http.GetAsync("/v1/entities")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            try
            {
                await app.StopAsync();
            }
            catch (AggregateException)
            {
                // Ignore known workflow-core Stop() teardown race.
            }
        }
    }

    [Fact]
    public async Task Command_submission_persists_on_disk_and_replays_idempotently_across_host_restart()
    {
        const string chartJson = """
        {
          "entityType": "session",
          "version": 1,
          "initial": "running",
          "states": {
            "running": {
              "on": {
                "kata.done": [ { "to": "running" } ]
              }
            }
          }
        }
        """;

        // Host 1: publish definition, create entity, submit self-looping command with payload.
        var host1 = new FileSystemAppFactory(_root);
        await host1.InitializeAsync();
        try
        {
            var client = host1.CreateAuthenticatedClient();

            var published = await client.PostAsJsonAsync("/v1/definitions", new
            {
                id = "session-chart",
                kind = "Statechart",
                text = chartJson,
            });
            published.StatusCode.Should().Be(HttpStatusCode.Created);

            var created = await client.PostAsJsonAsync("/v1/entities", new
            {
                id = "SESSION-1",
                definitionId = "session-chart",
                data = new { branch = "main" },
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created);

            var submit = await client.PostAsJsonAsync("/v1/entities/SESSION-1/commands", new
            {
                commandId = "cmd-kata-done-1",
                @event = "kata.done",
                payload = new { verdict = "pass", turns = 4 },
            });
            submit.StatusCode.Should().Be(HttpStatusCode.Accepted);
            submit.Headers.Location!.ToString().Should().Be("/v1/commands/cmd-kata-done-1");

            var receipt = await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-kata-done-1");
            receipt.GetProperty("status").GetString().Should().Be("applied");

            File.Exists(Path.Combine(_root, "entities", "SESSION-1.json")).Should().BeTrue();
            File.Exists(Path.Combine(_root, "commands", "cmd-kata-done-1.json")).Should().BeTrue();
        }
        finally
        {
            await host1.DisposeAsync();
        }

        // Host 2: fresh process over the same folder on disk replays the command idempotently.
        var host2 = new FileSystemAppFactory(_root);
        await host2.InitializeAsync();
        try
        {
            var client = host2.CreateAuthenticatedClient();

            var replay = await client.PostAsJsonAsync("/v1/entities/SESSION-1/commands", new
            {
                commandId = "cmd-kata-done-1",
                @event = "kata.done",
                payload = new { turns = 4, verdict = "pass" },
            });
            replay.StatusCode.Should().Be(HttpStatusCode.Accepted);

            var receipt = await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-kata-done-1");
            receipt.GetProperty("status").GetString().Should().Be("applied");

            // Self-looping event must have been applied exactly once across both hosts.
            var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/SESSION-1/transitions");
            transitions.GetArrayLength().Should().Be(1);

            var entity = await client.GetFromJsonAsync<JsonElement>("/v1/entities/SESSION-1");
            entity.GetProperty("seq").GetInt64().Should().Be(1);
            entity.GetProperty("data").GetProperty("verdict").GetString().Should().Be("pass");

            // Reusing the same commandId with different content after restart is still a 409 Conflict.
            var conflict = await client.PostAsJsonAsync("/v1/entities/SESSION-1/commands", new
            {
                commandId = "cmd-kata-done-1",
                @event = "kata.done",
                payload = new { verdict = "fail", turns = 4 },
            });
            conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }
        finally
        {
            await host2.DisposeAsync();
        }
    }

    [Fact]
    public async Task Killing_the_host_mid_activity_and_restarting_relaunches_the_activity_and_advances_the_entity()
    {
        const string chartJson = """
        {
          "entityType": "job",
          "version": 1,
          "initial": "queued",
          "states": {
            "queued": {
              "on": {
                "start": [ { "to": "working" } ]
              }
            },
            "working": {
              "activity": "recoverable-job-wf",
              "on": {
                "job.finished": [ { "to": "done" } ]
              }
            },
            "done": { "terminal": true }
          }
        }
        """;

        var gate = new RecoveryActivityGate();

        // Host 1: activity starts running and blocks indefinitely; host is torn down mid-activity.
        var host1 = new FileSystemAppFactory(_root)
        {
            ConfigureBuilder = b =>
            {
                b.Services.AddSingleton(gate);
                b.Services.AddTransient<GatedActivityStep>();
            },
            BeforeStart = sp =>
            {
                var registry = sp.GetRequiredService<IWorkflowRegistry>();
                registry.RegisterWorkflow(BuildRecoverableActivity("recoverable-job-wf"));
            },
        };
        await host1.InitializeAsync();
        try
        {
            var client = host1.CreateAuthenticatedClient();

            var published = await client.PostAsJsonAsync("/v1/definitions", new
            {
                id = "job-chart",
                kind = "Statechart",
                text = chartJson,
            });
            published.StatusCode.Should().Be(HttpStatusCode.Created);

            var created = await client.PostAsJsonAsync("/v1/entities", new
            {
                id = "JOB-CRASH-1",
                definitionId = "job-chart",
                data = new { task = "compile" },
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created);

            var submitted = await client.PostAsJsonAsync("/v1/entities/JOB-CRASH-1/commands", new
            {
                commandId = "cmd-start-1",
                @event = "start",
            });
            submitted.StatusCode.Should().Be(HttpStatusCode.Accepted);

            // Prove the activity actually started executing on Host 1 before we kill the host.
            await gate.FirstAttemptStarted.Task.WaitAsync(TestTimeouts.ToFinish(TimeSpan.FromSeconds(10)));

            var midFlight = await client.GetFromJsonAsync<JsonElement>("/v1/entities/JOB-CRASH-1");
            midFlight.GetProperty("state").GetString().Should().Be("working");
            midFlight.GetProperty("status").GetString().Should().Be("InProgress");
            midFlight.GetProperty("seq").GetInt64().Should().Be(1);
        }
        finally
        {
            // Tear down Host 1 while the activity is still parked mid-flight (never completed).
            await host1.DisposeAsync();
        }

        // Verify on disk that the entity was left InProgress in "working" when Host 1 died.
        var diskEntity = new FileSystemEntityStore(Path.Combine(_root, "entities")).Load("JOB-CRASH-1");
        diskEntity.Should().NotBeNull();
        diskEntity!.State.Should().Be("working");
        diskEntity.Status.Should().Be(EntityStatus.InProgress);
        diskEntity.Seq.Should().Be(1);

        // Host 2: fresh in-memory WorkflowCore host over the same folder. ActivityStartupRecovery
        // must automatically relaunch "recoverable-job-wf" at startup and move the entity to "done".
        gate.AllowSubsequentAttemptsToComplete = true;
        var host2 = new FileSystemAppFactory(_root)
        {
            ConfigureBuilder = b =>
            {
                b.Services.AddSingleton(gate);
                b.Services.AddTransient<GatedActivityStep>();
            },
            BeforeStart = sp =>
            {
                var registry = sp.GetRequiredService<IWorkflowRegistry>();
                registry.RegisterWorkflow(BuildRecoverableActivity("recoverable-job-wf"));
            },
        };
        await host2.InitializeAsync();
        try
        {
            var client = host2.CreateAuthenticatedClient();

            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(20));
            JsonElement entity = default;
            while (DateTime.UtcNow < deadline)
            {
                entity = await client.GetFromJsonAsync<JsonElement>("/v1/entities/JOB-CRASH-1");
                if (entity.GetProperty("state").GetString() == "done")
                {
                    break;
                }

                await Task.Delay(50);
            }

            entity.GetProperty("state").GetString().Should().Be(
                "done",
                "restarting the host over an InProgress FileSystem entity must relaunch its orphaned activity");
            entity.GetProperty("status").GetString().Should().Be("Completed");
            entity.GetProperty("seq").GetInt64().Should().Be(2);
            gate.Attempts.Should().BeGreaterThanOrEqualTo(2);

            var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/JOB-CRASH-1/transitions");
            transitions.GetArrayLength().Should().Be(2);
            transitions[0].GetProperty("to").GetString().Should().Be("working");
            transitions[1].GetProperty("event").GetString().Should().Be("job.finished");
            transitions[1].GetProperty("to").GetString().Should().Be("done");
        }
        finally
        {
            await host2.DisposeAsync();
        }
    }

    private static WorkflowDefinition BuildRecoverableActivity(string id)
    {
        var definition = new WorkflowDefinition
        {
            Id = id,
            Version = 1,
            DataType = typeof(JsonObject),
        };

        definition.Steps.Add(new WorkflowStep<GatedActivityStep>
        {
            Id = 0,
            Name = "work",
            ExternalId = "work",
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        });

        return definition;
    }

    private sealed class RecoveryActivityGate
    {
        private int _attempts;

        public TaskCompletionSource<bool> FirstAttemptStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile bool AllowSubsequentAttemptsToComplete;

        public int Attempts => Volatile.Read(ref _attempts);

        public int RecordAttempt() => Interlocked.Increment(ref _attempts);
    }

    private sealed class GatedActivityStep(RecoveryActivityGate gate) : StepBodyAsync
    {
        public override Task<ExecutionResult> RunAsync(IStepExecutionContext context)
        {
            var attempt = gate.RecordAttempt();
            if (attempt == 1 && !gate.AllowSubsequentAttemptsToComplete)
            {
                gate.FirstAttemptStarted.TrySetResult(true);
                // Keep the activity workflow alive/in-flight until Host 1 is killed.
                return Task.FromResult(ExecutionResult.Sleep(TimeSpan.FromHours(1), persistenceData: null));
            }

            var data = (JsonObject)context.Workflow.Data;
            data["event"] = "job.finished";
            return Task.FromResult(ExecutionResult.Next());
        }
    }
}
