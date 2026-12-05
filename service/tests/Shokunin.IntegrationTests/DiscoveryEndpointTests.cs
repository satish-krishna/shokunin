using System;
using System.Collections.Generic;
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
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shokunin.Auth.LocalToken;
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.Hosting.Persistence.FileSystem;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Discovery.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Durable;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Metadata;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.IntegrationTests;

public sealed class DiscoveryEndpointTests
{
    public enum FraudDecision { Approve, Reject, Escalate }

    public sealed record FraudCheckIn(string OrderId, decimal Amount);
    public sealed record FraudCheckOut(FraudDecision Decision, string? Reason);

    public sealed class FraudCheckStep : SchemaStep<FraudCheckIn, FraudCheckOut>, IStepMetadata
    {
        public static StepMetadata Metadata { get; } = new(
            DisplayName: "Fraud Check",
            Description: "Evaluates order fraud risk and emits approve, reject, or escalate.",
            Category: "Risk",
            Tags: ["payments", "risk"],
            Version: "1.0.0",
            Icon: "shield-check",
            DefaultOutcomePath: "$.decision");

        protected override Task<FraudCheckOut> Execute(FraudCheckIn input, IStepExecutionContext ctx) =>
            Task.FromResult(new FraudCheckOut(FraudDecision.Approve, null));
    }

    public sealed class LegacyAuditHookStep : StepBody
    {
        public override ExecutionResult Run(IStepExecutionContext context) => ExecutionResult.Next();
    }

    private const string ReviewWorkflowJson = """
        {
          "id": "order-review-wf",
          "version": 2,
          "inputLanguage": "jmespath",
          "metadata": {
            "displayName": "Order Review Workflow",
            "description": "Runs fraud check and emits review outcome events.",
            "category": "Orders",
            "tags": ["orders", "risk"],
            "inputSchema": {
              "type": "object",
              "properties": { "orderId": { "type": "string" } },
              "required": ["orderId"]
            },
            "outputSchema": {
              "type": "object",
              "properties": { "event": { "type": "string" } }
            },
            "emittedEvents": [
              {
                "event": "order.approved",
                "description": "Order passed fraud screening.",
                "payloadSchema": { "type": "object", "properties": { "score": { "type": "number" } } }
              },
              {
                "event": "order.rejected",
                "description": "Order failed fraud screening."
              }
            ]
          },
          "steps": [
            {
              "id": "check",
              "stepType": "fraud-check",
              "outputPath": "$.fraud",
              "next": "pause"
            },
            {
              "id": "pause",
              "stepType": "noop",
              "waitFor": { "event": "manual.confirm", "key": "$.orderId" }
            }
          ]
        }
        """;

    private const string SecondaryWorkflowJson = """
        {
          "id": "z-notify-wf",
          "version": 1,
          "metadata": {
            "displayName": "Notify Customer",
            "description": "Sends a notification via legacy hook.",
            "category": "Notifications",
            "tags": ["notifications"]
          },
          "steps": [
            {
              "id": "notify",
              "stepType": "noop",
              "delay": "00:00:05"
            }
          ]
        }
        """;

    [Fact]
    public async Task Headless_desktop_host_discovers_unified_steps_capabilities_and_workflows_without_HTTP()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"shokunin_discovery_headless_{Guid.NewGuid():N}");
        try
        {
            var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.AddShokunin(shokunin =>
            {
                shokunin
                    .UseFileSystemPersistence(rootDir)
                    .UseInProcessUser("user:desktop")
                    .AddStep<FraudCheckStep>("fraud-check")
                    .AddStep<LegacyAuditHookStep>(
                        "legacy-audit",
                        new StepMetadata("Legacy Audit Hook", "Writes an audit trail.", "Compliance", Tags: ["audit"]))
                    .AddWorkflow(
                        new WorkflowDefinition { Id = "code-health-wf", Version = 1, DataType = typeof(JsonObject) },
                        new WorkflowMetadata
                        {
                            DisplayName = "Code Health Check",
                            Description = "Programmatically registered workflow.",
                            Category = "Diagnostics",
                            Tags = ["health"],
                        },
                        inputLanguage: "jsonpath",
                        referencedStepTypes: ["fraud-check", "unregistered-step"]);
            });

            using var host = builder.Build();
            await host.InitializeShokuninSchemaAsync();
            await host.StartAsync();

            try
            {
                // 1. Singleton IStepDiscovery directly from root DI (no scope needed).
                var stepDiscovery = host.Services.GetRequiredService<IStepDiscovery>();
                var allSteps = stepDiscovery.ListSteps(new StepDiscoveryQuery(IncludeSchemas: true));

                // Unified palette: 2 registered steps + all 9 built-in shapes = 11 total.
                allSteps.Should().HaveCount(11);
                allSteps.Should().Contain(s => s.LogicalName == "fraud-check" && s.Kind == StepKind.SchemaStep);
                allSteps.Should().Contain(s => s.LogicalName == "legacy-audit" && s.Kind == StepKind.CustomStep);
                allSteps.Should().Contain(s => s.LogicalName == "waitFor" && s.Kind == StepKind.BuiltIn);
                allSteps.Should().Contain(s => s.LogicalName == "foreach" && s.Kind == StepKind.BuiltIn);

                var fraud = stepDiscovery.GetStep("fraud-check");
                fraud.IsSuccess.Should().BeTrue();
                fraud.Value!.InputSchema.Should().NotBeNull();
                fraud.Value.OutputSchema.Should().NotBeNull();
                fraud.Value.OutputEnumFields.Should().ContainSingle(f =>
                    f.Path == "$.decision" && f.Values.SequenceEqual(new[] { "approve", "reject", "escalate" }));

                var legacy = stepDiscovery.GetStep("legacy-audit");
                legacy.IsSuccess.Should().BeTrue();
                legacy.Value!.Kind.Should().Be(StepKind.CustomStep);
                legacy.Value.InputSchema.Should().BeNull();
                legacy.Value.OutputSchema.Should().BeNull();

                var waitFor = stepDiscovery.GetStep("waitFor");
                waitFor.IsSuccess.Should().BeTrue();
                waitFor.Value!.Kind.Should().Be(StepKind.BuiltIn);
                waitFor.Value.ConfigSchema.Should().NotBeNull();
                waitFor.Value.Capabilities.SupportsOutputPath.Should().BeTrue();

                // 2. Singleton ICapabilitiesDiscovery directly from root DI.
                var capabilities = host.Services.GetRequiredService<ICapabilitiesDiscovery>().GetCapabilities();
                capabilities.ExpressionLanguages.Default.Should().Be("jsonpath");
                capabilities.ExpressionLanguages.Supported.Should().Contain(["jsonpath", "jmespath"]);
                capabilities.Statechart.GuardLanguage.Should().Be("jmespath");
                capabilities.Statechart.ReservedEventPrefix.Should().Be(ActivityConventions.ReservedEventPrefix);
                capabilities.Statechart.SystemEvents.Select(e => e.Event)
                    .Should().BeEquivalentTo([
                        ActivityConventions.FailedEvent,
                        ActivityConventions.SettledEvent,
                        ChildConventions.ChangedEvent,
                    ]);

                // 3. Publish a catalog workflow, then query scoped IWorkflowDiscovery.
                using (var scope = host.Services.CreateScope())
                {
                    var publisher = scope.ServiceProvider.GetRequiredService<DefinitionPublisher>();
                    var pub = await publisher.Publish(
                        new DefinitionDraft("order-review-wf", DefinitionKind.Workflow, ReviewWorkflowJson, "user:desktop"),
                        CancellationToken.None);
                    pub.IsSuccess.Should().BeTrue(pub.Error?.Message);

                    var wfDiscovery = scope.ServiceProvider.GetRequiredService<IWorkflowDiscovery>();
                    var page = await wfDiscovery.ListWorkflows(new WorkflowDiscoveryQuery(), CancellationToken.None);

                    page.Items.Select(w => w.Id).Should().BeEquivalentTo(["code-health-wf", "order-review-wf"]);
                    page.Items.Select(w => w.Id).Should().NotContain(TransitionWorkflow.Id);
                    page.Items.Select(w => w.Id).Should().NotContain(EscalationTimerWorkflow.Id);
                    page.Items.Select(w => w.Id).Should().NotContain(EscalationBridgeWorkflow.Id);

                    var detail = await wfDiscovery.GetWorkflow("order-review-wf", null, CancellationToken.None);
                    detail.IsSuccess.Should().BeTrue();
                    detail.Value!.CatalogVersion.Should().Be(1);
                    detail.Value.DefinitionVersion.Should().Be(2);
                    detail.Value.InputLanguage.Should().Be("jmespath");
                    detail.Value.EmittedEvents.Select(e => e.Event).Should().BeEquivalentTo(["order.approved", "order.rejected"]);
                    detail.Value.ReferencedStepTypes.Should().BeEquivalentTo(["fraud-check"]);
                    detail.Value.MissingStepTypes.Should().BeEmpty();
                    detail.Value.StepCount.Should().Be(2);

                    var codeDetail = await wfDiscovery.GetWorkflow("code-health-wf", null, CancellationToken.None);
                    codeDetail.IsSuccess.Should().BeTrue();
                    codeDetail.Value!.Source.Should().Be(WorkflowSource.Code);
                    codeDetail.Value.MissingStepTypes.Should().BeEquivalentTo(["unregistered-step"]);
                }
            }
            finally
            {
                try { await host.StopAsync(); }
                catch (AggregateException) { }
            }
        }
        finally
        {
            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Http_discovery_endpoints_enforce_auth_and_serve_steps_workflows_and_capabilities()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"shokunin_discovery_http_{Guid.NewGuid():N}");
        const string token = "discovery-test-token-1234567890";
        WebApplication? app = null;

        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Environment.EnvironmentName = Environments.Development;
            builder.Logging.ClearProviders();

            builder.AddShokuninWeb(shokunin =>
            {
                shokunin
                    .UseFileSystemPersistence(rootDir)
                    .UseLocalTokenAuth(token, actor: "user:builder")
                    .AddStep<FraudCheckStep>("fraud-check")
                    .AddStep<LegacyAuditHookStep>(
                        "legacy-audit",
                        new StepMetadata("Legacy Audit Hook", "Writes an audit trail.", "Compliance", Tags: ["audit"]))
                    .AddWorkflow(
                        new WorkflowDefinition { Id = "code-health-wf", Version = 1, DataType = typeof(JsonObject) },
                        new WorkflowMetadata
                        {
                            DisplayName = "Code Health Check",
                            Description = "Programmatically registered workflow.",
                            Category = "Diagnostics",
                            Tags = ["health"],
                        });
            });

            app = builder.Build();
            await app.InitializeShokuninSchemaAsync();
            app.UseShokuninHost();
            await app.StartAsync();

            using var anonClient = app.GetTestClient();
            using var client = app.GetTestClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // 1. Auth enforcement: unauthenticated callers get 401 on all 5 discovery endpoints.
            foreach (var path in new[]
            {
                "/v1/discovery/steps",
                "/v1/discovery/steps/fraud-check",
                "/v1/discovery/workflows",
                "/v1/discovery/workflows/code-health-wf",
                "/v1/discovery/capabilities",
            })
            {
                (await anonClient.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }

            // 2. Unified step listing always returns registered steps + all 9 built-in shapes.
            var stepsResp = await client.GetAsync("/v1/discovery/steps");
            stepsResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var stepsBody = await stepsResp.Content.ReadFromJsonAsync<JsonElement>();
            var stepItems = stepsBody.GetProperty("items").EnumerateArray().ToList();
            stepItems.Should().HaveCount(11);
            stepItems.Single(x => x.GetProperty("logicalName").GetString() == "fraud-check")
                .GetProperty("inputSchema").ValueKind.Should().Be(JsonValueKind.Null, "includeSchemas defaults to false");

            // With includeSchemas=true, schemas are native JSON objects.
            var withSchemasBody = await client.GetFromJsonAsync<JsonElement>("/v1/discovery/steps?includeSchemas=true&kind=schemaStep");
            var schemaStepItem = withSchemasBody.GetProperty("items").EnumerateArray().Single();
            schemaStepItem.GetProperty("logicalName").GetString().Should().Be("fraud-check");
            schemaStepItem.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("orderId", out _).Should().BeTrue();
            schemaStepItem.GetProperty("outputEnumFields")[0].GetProperty("path").GetString().Should().Be("$.decision");

            // Point-read custom step and built-in shape.
            var waitForBody = await client.GetFromJsonAsync<JsonElement>("/v1/discovery/steps/waitFor");
            waitForBody.GetProperty("kind").GetString().Should().Be("builtIn");
            waitForBody.GetProperty("configSchema").GetProperty("type").GetString().Should().Be("object");

            (await client.GetAsync("/v1/discovery/steps/no-such-step")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/v1/discovery/steps?kind=invalid")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

            // 3. Publish two catalog workflows and verify discovery list, filtering, paging, and point-read.
            (await client.PostAsJsonAsync("/v1/definitions", new
            {
                id = "order-review-wf",
                kind = "Workflow",
                text = ReviewWorkflowJson,
            })).StatusCode.Should().Be(HttpStatusCode.Created);

            (await client.PostAsJsonAsync("/v1/definitions", new
            {
                id = "z-notify-wf",
                kind = "Workflow",
                text = SecondaryWorkflowJson,
            })).StatusCode.Should().Be(HttpStatusCode.Created);

            // Page 1 (limit=2 -> code-health-wf, order-review-wf, with nextCursor).
            var wfPage1 = await client.GetFromJsonAsync<JsonElement>("/v1/discovery/workflows?limit=2");
            var page1Ids = wfPage1.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToArray();
            page1Ids.Should().Equal("code-health-wf", "order-review-wf");
            var nextCursor = wfPage1.GetProperty("nextCursor").GetString();
            nextCursor.Should().NotBeNullOrWhiteSpace();

            // Page 2 (z-notify-wf, nextCursor null).
            var wfPage2 = await client.GetFromJsonAsync<JsonElement>($"/v1/discovery/workflows?limit=2&cursor={Uri.EscapeDataString(nextCursor!)}");
            var page2Ids = wfPage2.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToArray();
            page2Ids.Should().Equal("z-notify-wf");
            wfPage2.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);

            // Workflow detail endpoint.
            var wfDetail = await client.GetFromJsonAsync<JsonElement>("/v1/discovery/workflows/order-review-wf");
            wfDetail.GetProperty("displayName").GetString().Should().Be("Order Review Workflow");
            wfDetail.GetProperty("catalogVersion").GetInt32().Should().Be(1);
            wfDetail.GetProperty("definitionVersion").GetInt32().Should().Be(2);
            wfDetail.GetProperty("inputSchema").GetProperty("type").GetString().Should().Be("object");
            wfDetail.GetProperty("emittedEvents").EnumerateArray().Select(e => e.GetProperty("event").GetString())
                .Should().Equal("order.approved", "order.rejected");

            // Internal statechart workflows are never discoverable.
            (await client.GetAsync($"/v1/discovery/workflows/{TransitionWorkflow.Id}")).StatusCode
                .Should().Be(HttpStatusCode.NotFound);

            // 4. Capabilities endpoint.
            var caps = await client.GetFromJsonAsync<JsonElement>("/v1/discovery/capabilities");
            caps.GetProperty("expressionLanguages").GetProperty("default").GetString().Should().Be("jsonpath");
            caps.GetProperty("statechart").GetProperty("guardLanguage").GetString().Should().Be("jmespath");
            caps.GetProperty("statechart").GetProperty("reservedEventPrefix").GetString().Should().Be("activity.");

            (await client.GetAsync("/v1/discovery/capabilities?section=unknown")).StatusCode
                .Should().Be(HttpStatusCode.BadRequest);
        }
        finally
        {
            if (app is not null)
            {
                try { await app.StopAsync(); }
                catch (AggregateException) { }
                await app.DisposeAsync();
            }

            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Http_discovery_endpoints_return_403_when_caller_lacks_definitions_read_scope()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"shokunin_discovery_403_{Guid.NewGuid():N}");
        const string token = "discovery-forbidden-token-1234567890";
        WebApplication? app = null;

        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Environment.EnvironmentName = Environments.Development;
            builder.Logging.ClearProviders();

            builder.AddShokuninWeb(shokunin =>
            {
                shokunin
                    .UseFileSystemPersistence(rootDir)
                    .UseLocalTokenAuth(token, actor: "user:limited", o => o.GrantedScopes = [Scopes.EntitiesRead])
                    .AddStep<FraudCheckStep>("fraud-check");
            });

            app = builder.Build();
            await app.InitializeShokuninSchemaAsync();
            app.UseShokuninHost();
            await app.StartAsync();

            using var client = app.GetTestClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            foreach (var path in new[]
            {
                "/v1/discovery/steps",
                "/v1/discovery/steps/fraud-check",
                "/v1/discovery/workflows",
                "/v1/discovery/workflows/any-wf",
                "/v1/discovery/capabilities",
            })
            {
                (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }
        }
        finally
        {
            if (app is not null)
            {
                try { await app.StopAsync(); }
                catch (AggregateException) { }
                await app.DisposeAsync();
            }

            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }
}
