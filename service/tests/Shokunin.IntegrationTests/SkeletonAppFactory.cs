using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using EphemeralMongo;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Boots Shokunin.Host over an ephemeral single-node replica-set Mongo (workflow-core
/// needs transactions), injecting the connection settings the Workflows module reads at
/// registration, and stubs the toy API client so the end-to-end test makes no external call.</summary>
/// <remarks>
/// Config is injected via process environment variables (the ASP.NET Core "__" section
/// delimiter), not <c>ConfigureAppConfiguration</c>. <c>WorkflowsModule.Register</c> reads
/// <c>Workflows:ConnectionString</c> eagerly, synchronously, before <c>WebApplicationBuilder.
/// Build()</c> runs -- but <c>WebApplicationFactory</c>'s <c>ConfigureWebHost</c>/
/// <c>ConfigureAppConfiguration</c> hook is only invoked from inside the deferred host-building
/// pipeline that <c>Build()</c> itself drives, which is too late for that eager read (verified:
/// the delegate fires strictly after Program.cs's own pre-Build code already ran). Environment
/// variables sidestep this: <c>WebApplication.CreateBuilder(args)</c> reads
/// <c>Environment.GetEnvironmentVariables()</c> synchronously as part of construction, in the
/// same test process, so setting them before <c>CreateClient()</c> triggers <c>Program.Main</c>
/// guarantees they are visible by the time <c>Register</c> reads configuration.
///
/// All three <c>Workflows:*</c> values (<c>ConnectionString</c>, <c>DatabaseName</c>,
/// <c>ApiUrl</c>) flow through this single env-var channel -- there is no second,
/// <c>ConfigureAppConfiguration</c>-based path for any of them. A prior revision set
/// <c>ApiUrl</c> via both channels; that is a two-source-of-truth trap (a subclass could
/// override one channel and silently diverge from the other), so it was retired even though
/// <c>ApiUrl</c> alone is read late enough (inside <c>CallApiStep</c>, after <c>Build()</c>)
/// that either channel would have worked for it in isolation.
///
/// Isolation safety: these env vars are process-global. Exactly one live
/// <c>SkeletonAppFactory</c> may exist per test, fully initialized (through
/// <c>CreateClient()</c>) before another test constructs a second one -- two factories with
/// different connection strings racing to set the same env var would corrupt each other. This
/// repo's <c>xunit.runner.json</c> (<c>parallelizeAssembly:false</c>, disabled test-collection
/// parallelism) is what actually guarantees that non-overlap; if that file is ever removed or
/// edited, the failure mode is not a compile error but a rare, hard-to-diagnose flake (a test
/// silently pointed at another test's Mongo instance).
/// </remarks>
public class SkeletonAppFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>The canned body the stubbed toy API returns; the record's Payload ends up equal to it.</summary>
    public const string StubApiBody = "hello-from-stub";

    private IMongoRunner? _runner;

    public string ConnectionString { get; private set; } = "";
    public string DatabaseName => "shokunin_skeleton";

    /// <summary>The single source of truth for every <c>Workflows:*</c> env var this factory sets.
    /// Populated once <c>ConnectionString</c> is known, applied and torn down as one unit.</summary>
    private Dictionary<string, string?> EnvVars => new()
    {
        ["Workflows__ConnectionString"] = ConnectionString,
        ["Workflows__DatabaseName"] = DatabaseName,
        ["Workflows__ApiUrl"] = "http://toy-api.local/echo",
    };

    public async Task InitializeAsync()
    {
        _runner = await MongoRunner.RunAsync(new MongoRunnerOptions { UseSingleNodeReplicaSet = true });
        ConnectionString = _runner.ConnectionString;

        foreach (var (key, value) in EnvVars)
            Environment.SetEnvironmentVariable(key, value);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient("toy-api")
                .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(StubApiBody));
        });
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

        _runner?.Dispose();

        foreach (var key in EnvVars.Keys)
            Environment.SetEnvironmentVariable(key, null);
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
