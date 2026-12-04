using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shokunin.Auth.Jwt;
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.Hosting.Persistence.FileSystem;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// End-to-end verification of the modular hosting packages across headless in-process desktop hosts,
/// catalog-driven workflow registration and restart reload, embedded ASP.NET Core web app coexistence,
/// fail-fast auth guards, and customizable JWT claim mappers.
/// </summary>
public sealed class ModularHostingTests
{
    private const string ReviewStatechartJson = """
        {
          "entityType": "document",
          "version": 1,
          "initial": "draft",
          "states": {
            "draft": {
              "on": {
                "submit": [ { "to": "verifying" } ]
              }
            },
            "verifying": {
              "activity": "verify-doc-wf",
              "on": {
                "verify.passed": [ { "to": "approved" } ]
              }
            },
            "approved": { "terminal": true }
          }
        }
        """;

    private const string VerifyWorkflowJson = """
        {
          "id": "verify-doc-wf",
          "version": 1,
          "metadata": {
            "displayName": "Verify Document",
            "description": "Emits verify.passed for document verification.",
            "category": "Verification",
            "emittedEvents": [
              { "event": "verify.passed", "description": "Document passed verification." }
            ]
          },
          "steps": [
            {
              "id": "run-check",
              "stepType": "emit-verify-passed",
              "inputPath": "$",
              "outputPath": "$.event"
            }
          ]
        }
        """;

    private sealed record EmptyInput;

    private sealed class EmitVerifyPassedStep : SchemaStep<EmptyInput, string>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new(
            DisplayName: "Emit Verify Passed",
            Description: "Returns verify.passed outcome for modular hosting tests.",
            Category: "Test");

        protected override Task<string> Execute(EmptyInput input, IStepExecutionContext context) =>
            Task.FromResult("verify.passed");
    }

    [Fact]
    public async Task Headless_desktop_host_runs_catalog_published_workflow_and_reloads_on_restart()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"shokunin_headless_{Guid.NewGuid():N}");
        try
        {
            // Boot #1: pure IHost (no WebApplication, no Kestrel, no FastEndpoints).
            using (var host1 = BuildHeadlessHost(rootDir, actor: "user:desktop-app"))
            {
                await host1.InitializeShokuninSchemaAsync();
                await host1.StartAsync();

                try
                {
                    using (var scope = host1.Services.CreateScope())
                    {
                        var publisher = scope.ServiceProvider.GetRequiredService<DefinitionPublisher>();

                        var wfResult = await publisher.Publish(
                            new DefinitionDraft("verify-doc-wf", DefinitionKind.Workflow, VerifyWorkflowJson, "user:desktop-app"),
                            CancellationToken.None);
                        wfResult.IsSuccess.Should().BeTrue(wfResult.Error?.Message);

                        var scResult = await publisher.Publish(
                            new DefinitionDraft("document-sc", DefinitionKind.Statechart, ReviewStatechartJson, "user:desktop-app"),
                            CancellationToken.None);
                        scResult.IsSuccess.Should().BeTrue(scResult.Error?.Message);
                    }

                    // The workflow definition published to the catalog is immediately registered in WorkflowCore.
                    var registry = host1.Services.GetRequiredService<IWorkflowRegistry>();
                    registry.IsRegistered("verify-doc-wf", 1).Should().BeTrue();

                    using (var scope = host1.Services.CreateScope())
                    {
                        var creator = scope.ServiceProvider.GetRequiredService<EntityCreator>();
                        var created = await creator.Create(
                            new CreateEntityCommand("doc-1", "document-sc", null, new JsonObject()),
                            CancellationToken.None);
                        created.IsSuccess.Should().BeTrue(created.Error?.Message);

                        var submitter = scope.ServiceProvider.GetRequiredService<CommandSubmitter>();
                        var submitted = await submitter.Submit(
                            new SubmitCommandCommand("cmd-1", "doc-1", "submit", null),
                            CancellationToken.None);
                        submitted.IsSuccess.Should().BeTrue(submitted.Error?.Message);
                    }

                    var finalEntity = await WaitForEntityState(host1.Services, "doc-1", "approved");
                    finalEntity.Status.Should().Be(EntityStatus.Completed);

                    using (var scope = host1.Services.CreateScope())
                    {
                        var reader = scope.ServiceProvider.GetRequiredService<EntityReader>();
                        var log = reader.Transitions("doc-1");
                        log.IsSuccess.Should().BeTrue();
                        log.Value!.First().By.Should().Be("user:desktop-app");
                    }
                }
                finally
                {
                    await StopHostSafely(host1);
                }
            }

            // Boot #2: brand-new host over the SAME folder without republishing any definitions.
            // ShokuninRuntimeHostedService must reload active workflows from IDefinitionStore on startup.
            using (var host2 = BuildHeadlessHost(rootDir, actor: "user:desktop-app-2"))
            {
                await host2.InitializeShokuninSchemaAsync();
                await host2.StartAsync();

                try
                {
                    var registry2 = host2.Services.GetRequiredService<IWorkflowRegistry>();
                    registry2.IsRegistered("verify-doc-wf", 1).Should().BeTrue(
                        "active workflow definitions in IDefinitionStore must auto-register on host startup");

                    using (var scope = host2.Services.CreateScope())
                    {
                        var creator = scope.ServiceProvider.GetRequiredService<EntityCreator>();
                        var created = await creator.Create(
                            new CreateEntityCommand("doc-2", "document-sc", null, new JsonObject()),
                            CancellationToken.None);
                        created.IsSuccess.Should().BeTrue(created.Error?.Message);

                        var submitter = scope.ServiceProvider.GetRequiredService<CommandSubmitter>();
                        var submitted = await submitter.Submit(
                            new SubmitCommandCommand("cmd-2", "doc-2", "submit", null),
                            CancellationToken.None);
                        submitted.IsSuccess.Should().BeTrue(submitted.Error?.Message);
                    }

                    var finalEntity2 = await WaitForEntityState(host2.Services, "doc-2", "approved");
                    finalEntity2.Status.Should().Be(EntityStatus.Completed);
                }
                finally
                {
                    await StopHostSafely(host2);
                }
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
    public async Task Embedded_web_app_coexists_with_parent_routes_and_custom_auth()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"shokunin_embedded_{Guid.NewGuid():N}");
        WebApplication? app = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Environment.EnvironmentName = Environments.Development;
            builder.Logging.ClearProviders().AddConsole().AddDebug();

            // Parent web app configures its OWN authentication scheme before adding Shokunin.
            builder.Services
                .AddAuthentication(ParentAppAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, ParentAppAuthHandler>(
                    ParentAppAuthHandler.SchemeName, _ => { });

            builder.AddShokuninWeb(shokunin =>
            {
                shokunin
                    .UseFileSystemPersistence(rootDir)
                    .UseCustomAuth<ParentAppCurrentUser>()
                    .ConfigureWeb(web => web.ConfigureForEmbeddedApp(routePrefix: "shokunin"));
            });

            app = builder.Build();
            await app.InitializeShokuninSchemaAsync();

            app.UseAuthentication();
            app.UseAuthorization();

            // Parent app's own public route must stay reachable (Shokunin did not hijack FallbackPolicy).
            app.MapGet("/app/ping", () => Results.Ok(new { status = "parent-ok" }));

            app.MapShokuninEndpoints();
            await app.StartAsync();

            var client = app.GetTestClient();

            // 1. Parent app's public route works unauthenticated.
            var pingResponse = await client.GetAsync("/app/ping");
            pingResponse.StatusCode.Should().Be(HttpStatusCode.OK);

            // 2. Shokunin routes under /shokunin/v1/... still refuse unauthenticated callers.
            var unauthResponse = await client.GetAsync("/shokunin/v1/entities");
            unauthResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // 3. Caller authenticated by parent scheme WITHOUT required scope gets 403 Forbidden.
            var limitedReq = new HttpRequestMessage(HttpMethod.Get, "/shokunin/v1/entities");
            limitedReq.Headers.Add("X-Parent-User", "alice");
            limitedReq.Headers.Add("X-Parent-Scopes", Scopes.DefinitionsRead);
            var forbiddenResponse = await client.SendAsync(limitedReq);
            forbiddenResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // 4. Caller WITH required scopes can publish a statechart and create an entity.
            var publishReq = new HttpRequestMessage(HttpMethod.Post, "/shokunin/v1/definitions")
            {
                Content = JsonContent.Create(new
                {
                    id = "document-sc",
                    kind = "statechart",
                    text = ReviewStatechartJson,
                }),
            };
            publishReq.Headers.Add("X-Parent-User", "alice");
            publishReq.Headers.Add("X-Parent-Scopes", $"{Scopes.DefinitionsPublish} {Scopes.EntitiesWrite} {Scopes.EntitiesRead}");
            var publishResponse = await client.SendAsync(publishReq);
            publishResponse.StatusCode.Should().Be(HttpStatusCode.Created);

            var createReq = new HttpRequestMessage(HttpMethod.Post, "/shokunin/v1/entities")
            {
                Content = JsonContent.Create(new
                {
                    id = "embedded-doc-1",
                    definitionId = "document-sc",
                    data = new { },
                }),
            };
            createReq.Headers.Add("X-Parent-User", "alice");
            createReq.Headers.Add("X-Parent-Scopes", Scopes.EntitiesWrite);
            var createResponse = await client.SendAsync(createReq);
            createResponse.StatusCode.Should().Be(HttpStatusCode.Created);

            var getReq = new HttpRequestMessage(HttpMethod.Get, "/shokunin/v1/entities/embedded-doc-1");
            getReq.Headers.Add("X-Parent-User", "alice");
            getReq.Headers.Add("X-Parent-Scopes", Scopes.EntitiesRead);
            var getResponse = await client.SendAsync(getReq);
            getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            if (app is not null)
            {
                await StopHostSafely(app);
                await app.DisposeAsync();
            }

            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Web_host_refuses_to_build_without_an_auth_provider()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"shokunin_noauth_{Guid.NewGuid():N}");
        var builder = WebApplication.CreateBuilder();
        builder.AddShokuninWeb(shokunin =>
        {
            shokunin.UseFileSystemPersistence(rootDir);
        });

        var act = () => builder.Build();
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*No Shokunin authentication or identity provider*");
    }

    [Fact]
    public void Web_host_rejects_in_process_user_to_prevent_unauthenticated_http_exposure()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"shokunin_inproc_web_{Guid.NewGuid():N}");
        var builder = WebApplication.CreateBuilder();
        builder.AddShokuninWeb(shokunin =>
        {
            shokunin
                .UseFileSystemPersistence(rootDir)
                .UseInProcessUser("user:desktop");
        });

        var act = () => builder.Build();
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*UseInProcessUser is only permitted for headless hosts*");
    }

    [Fact]
    public void Headless_host_refuses_to_build_without_an_identity_provider()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"shokunin_headless_noauth_{Guid.NewGuid():N}");
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddShokunin(shokunin =>
        {
            shokunin.UseFileSystemPersistence(rootDir);
        });

        var act = () => builder.Build();
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*No Shokunin authentication or identity provider*");
    }

    [Fact]
    public void JwtCurrentUser_supports_custom_actor_and_scope_claim_mappers()
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("oid", "entra-user-42"),
                    new Claim("scp", "entities:read commands:submit"),
                ],
                authenticationType: "Bearer")),
        };

        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var options = new JwtAuthOptions
        {
            Authority = "https://login.microsoftonline.com/tenant/v2.0",
            Audience = "api://shokunin",
            ResolveActor = p => $"entra:{p.FindFirst("oid")?.Value}",
            ResolveScopes = p => (p.FindFirst("scp")?.Value ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal),
        };

        var currentUser = new JwtCurrentUser(accessor, options);
        currentUser.IsAuthenticated.Should().BeTrue();
        currentUser.Actor.Should().Be("entra:entra-user-42");
        currentUser.Scopes.Should().BeEquivalentTo(["entities:read", "commands:submit"]);
    }

    private static IHost BuildHeadlessHost(string rootDir, string actor)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().AddConsole().AddDebug();
        builder.AddShokunin(shokunin =>
        {
            shokunin
                .UseFileSystemPersistence(rootDir, pollInterval: TimeSpan.FromMilliseconds(50))
                .UseInProcessUser(actor)
                .AddStep<EmitVerifyPassedStep>("emit-verify-passed");
        });

        return builder.Build();
    }

    private static async Task<EntityInstance> WaitForEntityState(
        IServiceProvider services,
        string entityId,
        string expectedState)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(15));
        EntityInstance? last = null;
        while (DateTime.UtcNow < deadline)
        {
            using var scope = services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            last = store.Load(entityId);
            if (last is not null && string.Equals(last.State, expectedState, StringComparison.Ordinal))
            {
                return last;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"Entity '{entityId}' did not reach state '{expectedState}' before timeout (last state: '{last?.State}').");
    }

    private static async Task StopHostSafely(IHost host)
    {
        try
        {
            await host.StopAsync();
        }
        catch (AggregateException ex)
        {
            Console.Error.WriteLine($"ModularHostingTests teardown: ignored workflow-core Stop() race: {ex}");
        }
    }

    private sealed class ParentAppAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "ParentAppScheme";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = Request.Headers["X-Parent-User"].ToString();
            if (string.IsNullOrWhiteSpace(user))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var scopes = Request.Headers["X-Parent-Scopes"].ToString();
            var claims = new[]
            {
                new Claim("parent_user", user),
                new Claim("parent_scopes", scopes),
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class ParentAppCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
    {
        private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

        public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

        public string? Actor =>
            IsAuthenticated && Principal?.FindFirst("parent_user")?.Value is { Length: > 0 } name
                ? $"parent:{name}"
                : null;

        public IReadOnlySet<string> Scopes =>
            IsAuthenticated && Principal?.FindFirst("parent_scopes")?.Value is { Length: > 0 } raw
                ? raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
    }
}
