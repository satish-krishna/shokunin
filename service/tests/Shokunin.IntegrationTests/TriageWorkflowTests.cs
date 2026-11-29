using System;
using System.Net;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.IntegrationTests.Fakes;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.SharedKernel;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// End-to-end proof of the full slice-1 spine: <c>launch (kata-launch) -&gt; wait (parks on
/// kata.done) -&gt; route (branch on severity) -&gt; record</c> (Task 9). Uses the real host, the real
/// Postgres (Testcontainers) instance the factory spins up, and the publishing <see cref="FakeKataLauncher"/> (Task 7)
/// in place of the DI-registered <c>NotYetImplementedKataLauncher</c> stopgap (which throws --
/// the real launcher is Task 10). Both branches (severity "high" -&gt; escalate,
/// anything else -&gt; remediate, per <c>triage-workflow.json</c>'s "default") are exercised, and the
/// "high" case additionally asserts the OTHER branch's decision never landed -- the
/// double-routing regression guard, mirroring <c>LoaderBranchingTests</c>.
/// </summary>
[Collection(KeycloakCollection.Name)]
public class TriageWorkflowTests(KeycloakFixture keycloak)
{
    private sealed record StatusResponse(string Status);

    /// <summary>Extends <see cref="SkeletonAppFactory"/> to additionally replace
    /// <see cref="IKataLauncher"/> with a <see cref="FakeKataLauncher"/> configured to publish this
    /// test case's severity/recommendedAction on <c>kata.done</c>. The base factory's registration
    /// order (production services registered first inside <c>Program.Main</c>, this override
    /// appended via <c>ConfigureTestServices</c> afterward) means this registration is the LAST one
    /// for <see cref="IKataLauncher"/>, so it is the one the container resolves -- last-registration-
    /// wins is standard .NET DI behavior for a single (non-enumerable) dependency.</summary>
    private sealed class TriageAppFactory : SkeletonAppFactory
    {
        public string Severity { get; init; } = "";
        public string RecommendedAction { get; init; } = "";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IKataLauncher>(sp =>
                    new FakeKataLauncher(sp.GetRequiredService<IWorkflowHost>())
                    {
                        Verdict = new JsonObject
                        {
                            ["severity"] = Severity,
                            ["recommendedAction"] = RecommendedAction,
                        },
                    });
            });
        }
    }

    [Theory]
    [InlineData("high", "would-escalate")]
    [InlineData("low", "would-remediate")]
    public async Task Triage_branches_on_severity_and_records_the_decision(string severity, string expectedDecision)
    {
        var factory = new TriageAppFactory
        {
            Severity = severity, RecommendedAction = "check-logs", Authority = keycloak.Authority,
        };
        await ((IAsyncLifetime)factory).InitializeAsync();
        try
        {
            // CreateAuthenticatedClient() triggers Program.Main's host build, which is what actually
            // resolves IWorkflowHost (and every other DI registration) -- must happen before Services
            // is used, per SkeletonAppFactory's own remarks on env-var timing.
            var client = factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));
            var host = factory.Services.GetRequiredService<IWorkflowHost>();

            var seed = new JsonObject
            {
                ["spec"] = new JsonObject
                {
                    ["task"] = "triage-alert",
                    ["workdir"] = "/repo",
                    ["skills"] = new JsonArray("triage-alert"),
                    ["maxTurns"] = 8,
                    ["timeoutSecs"] = 600,
                },
            };
            var instanceId = await host.StartWorkflow("triage", seed);
            instanceId.Should().NotBeNullOrEmpty();

            // Poll status via the existing generic status endpoint (works for any workflow id --
            // no triage-specific transport needed) until Complete, bounded so a stall fails loud.
            // 60s, not 20s: generous headroom under load. The actual fix for cross-assembly
            // Mongo/CPU contention is running `dotnet test Shokunin.sln -maxcpucount:1` (see
            // CLAUDE.md); this wider deadline is defense in depth, not a substitute for that
            // flag. This exact test (severity: "high") is the one that timed out here when the
            // solution-level test run raced against the other two projects' Mongo instances.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            string? status = null;
            while (DateTime.UtcNow < deadline)
            {
                var resp = await client.GetAsync($"/v1/instances/{instanceId}");
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadFromJsonAsync<StatusResponse>();
                    status = body!.Status;
                    if (status == "Complete")
                    {
                        break;
                    }
                }
                await Task.Delay(200);
            }

            status.Should().Be("Complete");

            // The proof: the durable TriageDecision landed in Postgres, read straight from the
            // store (PgTriageDecisionStore) against a fresh DbContext pointed at the same
            // connection string/database the host itself was booted against.
            using var db = new TriageDbContext(
                new DbContextOptionsBuilder<TriageDbContext>().UseNpgsql(factory.ConnectionString).Options);
            var records = await new PgTriageDecisionStore(db).All(CancellationToken.None);

            // Exactly one decision recorded -- proves the branch ran exactly once (not both).
            records.Should().ContainSingle();
            records[0].Decision.Should().Be(expectedDecision);
            records[0].Severity.Should().Be(severity);
            records[0].RecommendedAction.Should().Be("check-logs");

            // Double-routing guard (mirrors LoaderBranchingTests): the OTHER branch's decision label
            // must never appear, regardless of which branch this case took.
            var otherDecision = expectedDecision == "would-escalate" ? "would-remediate" : "would-escalate";
            records.Should().NotContain(r => r.Decision == otherDecision);
        }
        finally
        {
            await ((IAsyncLifetime)factory).DisposeAsync();
        }
    }

    /// <summary>Proves the version segment is real routing, not an additive alias: the
    /// pre-Task-4 unversioned path must no longer resolve to anything. Needs a real token, not just
    /// an authenticated-but-scopeless one: an unmatched route falls under the same default-deny
    /// fallback policy as a matched one (ASP.NET Core's routing gives an unauthenticated caller no
    /// signal distinguishing "wrong route" from "no token" -- both answer 401), so proving the ROUTE
    /// itself is gone, rather than merely proving the caller is unauthenticated, needs a caller who
    /// would otherwise be let all the way through.</summary>
    [Fact]
    public async Task Unversioned_instance_route_is_not_served()
    {
        var factory = new SkeletonAppFactory { Authority = keycloak.Authority };
        await ((IAsyncLifetime)factory).InitializeAsync();
        try
        {
            var client = factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));

            var response = await client.GetAsync("/instances/does-not-matter");

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await ((IAsyncLifetime)factory).DisposeAsync();
        }
    }
}
