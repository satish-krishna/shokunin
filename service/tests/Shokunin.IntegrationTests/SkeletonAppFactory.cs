using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Boots Shokunin.Host over a real Postgres container (Testcontainers), injecting the
/// connection settings the composition root (<c>Program.cs</c>) reads at registration.</summary>
/// <remarks>
/// Config is injected via process environment variables (the ASP.NET Core "__" section
/// delimiter), not <c>ConfigureAppConfiguration</c>. <c>Program.cs</c> reads
/// <c>Workflows:ConnectionString</c> eagerly, synchronously, before <c>WebApplicationBuilder.
/// Build()</c> runs -- but <c>WebApplicationFactory</c>'s <c>ConfigureWebHost</c>/
/// <c>ConfigureAppConfiguration</c> hook is only invoked from inside the deferred host-building
/// pipeline that <c>Build()</c> itself drives, which is too late for that eager read (verified:
/// the delegate fires strictly after Program.cs's own pre-Build code already ran). Environment
/// variables sidestep this: <c>WebApplication.CreateBuilder(args)</c> reads
/// <c>Environment.GetEnvironmentVariables()</c> synchronously as part of construction, in the
/// same test process, so setting them before <c>CreateClient()</c> triggers <c>Program.Main</c>
/// guarantees they are visible by the time <c>Program.cs</c> reads configuration.
///
/// Only <c>Workflows:ConnectionString</c> flows through this env-var channel -- Postgres has no
/// separate database-name setting (it is embedded in the connection string) and there is no
/// second, <c>ConfigureAppConfiguration</c>-based path for it.
///
/// Isolation safety: these env vars are process-global. Exactly one live
/// <c>SkeletonAppFactory</c> may exist per test, fully initialized (through
/// <c>CreateClient()</c>) before another test constructs a second one -- two factories with
/// different connection strings racing to set the same env var would corrupt each other. This
/// repo's <c>xunit.runner.json</c> (<c>parallelizeAssembly:false</c>, disabled test-collection
/// parallelism) is what actually guarantees that non-overlap; if that file is ever removed or
/// edited, the failure mode is not a compile error but a rare, hard-to-diagnose flake (a test
/// silently pointed at another test's Postgres container).
/// </remarks>
public class SkeletonAppFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>Reused rather than reinvented (Task 8 ruling) -- the same Testcontainers-backed
    /// Postgres fixture pattern <c>PostgresTriageDecisionStoreTests</c> already uses.</summary>
    private readonly TriagePostgresFixture _postgres = new();

    public string ConnectionString => _postgres.ConnectionString;

    /// <summary>Set before InitializeAsync. Injected as an environment variable, not through
    /// ConfigureAppConfiguration, because Program.cs reads configuration before Build() -- see this
    /// type's existing remarks.</summary>
    public string? Authority { get; init; }

    /// <summary>Set before InitializeAsync, same channel as <see cref="Authority"/>.
    /// HostComposition.ConfigureServices now requires Security:Audience unconditionally (whole-branch
    /// review, Finding 4), so every factory needs a value even when no test in the class ever sends a
    /// token. Defaults to "shokunin-api", the audience the dev realm's shokunin-api client scope
    /// stamps onto every token it mints (tools/keycloak/setup-realm.sh) -- callers that authenticate
    /// against KeycloakFixture need no override; BootSmokeTests, which never presents a token at all,
    /// keeps the default too, since the value only matters once a token is actually validated.</summary>
    public string Audience { get; init; } = "shokunin-api";

    /// <summary>The single source of truth for every env var this factory sets. Populated once
    /// <c>ConnectionString</c> is known, applied and torn down as one unit.</summary>
    private Dictionary<string, string?> EnvVars => new()
    {
        ["Workflows__ConnectionString"] = ConnectionString,
        ["Security__Authority"] = Authority,
        ["Security__Audience"] = Audience,
    };

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_postgres).InitializeAsync();

        foreach (var (key, value) in EnvVars)
            Environment.SetEnvironmentVariable(key, value);
    }

    /// <summary>Drops the default Windows EventLog logging provider. Not a workflow-core
    /// workaround -- ASP.NET Core's own generic host adds it by default on Windows, and it is
    /// what turns a caught, transient background-poller failure into a process-crashing
    /// unhandled exception here: workflow-core's own <c>RunnablePoller</c> runs on a raw
    /// ThreadPool callback (not an awaited <c>Task</c>), and its "Stop background tasks"
    /// completing does not guarantee an already-dispatched poll iteration has actually returned
    /// -- tearing down this factory's Postgres container (<c>DisposeAsync</c>, right after host
    /// stop) can race a straggler iteration, which then throws a transient Npgsql exception. The
    /// poller catches that and calls <c>ILogger.LogError</c>, which is legitimate error handling
    /// -- but by then this factory's own host teardown has already disposed the DI container
    /// (including <c>ILoggerFactory</c>), and <c>EventLogLoggerProvider</c> throws
    /// <c>ObjectDisposedException</c> when written to post-disposal, which crashes the entire
    /// VSTest host process (an unhandled exception on a raw ThreadPool thread is fatal, unlike an
    /// unobserved <c>Task</c> exception). Console/Debug do not have this failure mode, so this
    /// keeps them and only drops EventLog.</summary>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureLogging(logging => logging.ClearProviders().AddConsole().AddDebug());
    }

    /// <summary>A client carrying a token with every scope. Tests that are not ABOUT authorization
    /// should not have to think about scopes, but they must still authenticate.</summary>
    public HttpClient CreateAuthenticatedClient(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        try
        {
            await DisposeAsync();
        }
        catch (AggregateException ex)
        {
            // A reproduced race inside workflow-core 3.14.0's OWN teardown sequence, not this
            // repo's code: WebApplicationFactory.DisposeAsync() -> Host.StopAsync() ->
            // WorkflowsInitializer.StopAsync() -> WorkflowHost.Stop() -> LifeCycleEventPublisher.
            // Stop()/QueueConsumer.Stop(), which under system load can throw
            // ObjectDisposedException or NullReferenceException depending on exactly which
            // internal field a still-mid-flight background worker task races against. Host.
            // ForeachService wraps every IHostedService.StopAsync() failure in an
            // AggregateException, which is the only thing narrowly caught here.
            //
            // Reproduced directly across multiple SkeletonAppFactory-backed tests
            // (BootSmokeTests, WalkingSkeletonTests) on short-lived host lifecycles (start,
            // one request, stop) -- exactly the shape a test factory has and a long-running
            // production host does not. CLAUDE.md's hard rule is never fork workflow-core, so
            // patching the library's own Stop() sequence is not on the table; this is a
            // teardown-only failure -- by the time DisposeAsync runs, the calling test's own
            // assertions have already executed and independently passed or failed, so letting a
            // teardown race fail the test on top of that would conflate "the test's behavior was
            // wrong" with "workflow-core's Stop() lost a race under load". Logged (not silently
            // dropped) so a genuinely NEW teardown failure mode is still visible in test output.
            Console.Error.WriteLine(
                $"SkeletonAppFactory teardown: ignored a known workflow-core Stop() race: {ex}");
        }

        // Clear env vars BEFORE tearing down the container -- EnvVars.Keys recomputes the
        // dictionary (it is a property, not a cached field), which reads _postgres.ConnectionString
        // again; disposing the container first would make that throw.
        foreach (var key in EnvVars.Keys)
            Environment.SetEnvironmentVariable(key, null);

        await ((IAsyncLifetime)_postgres).DisposeAsync();
    }
}
