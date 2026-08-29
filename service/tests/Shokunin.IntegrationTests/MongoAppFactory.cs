using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shokunin.Host;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Boots the service's real composition over an ephemeral mongod, WITHOUT going through Program.
/// </summary>
/// <remarks>
/// SkeletonAppFactory has to inject configuration through process environment variables, because
/// Program.cs reads configuration eagerly before Build() and WebApplicationFactory's ConfigureWebHost
/// hook fires after that read. This factory has no such constraint: it never boots Program, it builds
/// the host itself and hands HostComposition a PersistenceSelection directly. That is why it sets no
/// environment variables, and why the one-live-factory rule SkeletonAppFactory documents does not
/// extend to this type.
/// </remarks>
public sealed class MongoAppFactory : IAsyncLifetime
{
    private readonly TriageMongoFixture _mongo = new();
    private WebApplication? _app;

    public IServiceProvider Services =>
        _app?.Services ?? throw new InvalidOperationException("CreateClient() must be called first.");

    /// <summary>Set before InitializeAsync, matching SkeletonAppFactory's property of the same
    /// name. This factory has no process-global env-var constraint (see this type's remarks), so
    /// it is set directly on the builder's own Configuration rather than through an environment
    /// variable.</summary>
    public string? Authority { get; init; }

    /// <summary>Set before InitializeAsync, matching SkeletonAppFactory's property of the same name
    /// and default -- see its remarks for why every factory needs a value now that
    /// HostComposition.ConfigureServices requires Security:Audience unconditionally.</summary>
    public string Audience { get; init; } = "shokunin-api";

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_mongo).InitializeAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        // Defaults to Production otherwise (WebApplicationBuilder, unlike WebApplicationFactory<T>,
        // has no built-in "test host defaults to Development" behavior), and HostComposition ties
        // JwtBearerOptions.RequireHttpsMetadata to Environment.IsDevelopment(). Left at Production,
        // JwtBearerPostConfigureOptions throws synchronously the moment a request is authenticated
        // against KeycloakFixture's plain-http Authority ("MetadataAddress or Authority must use
        // HTTPS"), which reads as an entity/definition 500 rather than the auth misconfiguration it
        // actually is. SkeletonAppFactory never hits this because WebApplicationFactory<Program>
        // already defaults its hosting environment to Development.
        builder.Environment.EnvironmentName = Environments.Development;

        builder.Configuration["Security:Authority"] = Authority;
        builder.Configuration["Security:Audience"] = Audience;

        // Drops the default Windows EventLog logging provider. Not a workflow-core workaround --
        // ASP.NET Core's own generic host adds it by default on Windows, and it is what turns a
        // caught, transient background-poller failure into a process-crashing unhandled exception
        // here: workflow-core's own RunnablePoller runs on a raw ThreadPool callback (not an awaited
        // Task), and its "Stop background tasks" completing does not guarantee an already-dispatched
        // poll iteration has actually returned -- tearing down this factory's Mongo runner
        // (DisposeAsync, right after host stop) can race a straggler iteration, which then throws a
        // transient exception. The poller catches that and calls ILogger.LogError, which is
        // legitimate error handling -- but by then this factory's own host teardown has already
        // disposed the DI container (including ILoggerFactory), and EventLogLoggerProvider throws
        // ObjectDisposedException when written to post-disposal, which crashes the entire VSTest host
        // process (an unhandled exception on a raw ThreadPool thread is fatal, unlike an unobserved
        // Task exception). Console/Debug do not have this failure mode, so this keeps them and only
        // drops EventLog.
        builder.Logging.ClearProviders().AddConsole().AddDebug();

        var selection = new PersistenceSelection(
            PersistenceProvider.Mongo, _mongo.ConnectionString, $"shokunin_{Guid.NewGuid():N}");

        HostComposition.ConfigureServices(builder, selection);
        _app = builder.Build();
        await HostComposition.InitializeSchema(_app, selection);
        HostComposition.ConfigurePipeline(_app);
        await _app.StartAsync();
    }

    public HttpClient CreateClient() =>
        (_app ?? throw new InvalidOperationException("InitializeAsync() must be called first."))
            .GetTestClient();

    /// <summary>A client carrying a token with every scope. Tests that are not ABOUT authorization
    /// should not have to think about scopes, but they must still authenticate.</summary>
    public HttpClient CreateAuthenticatedClient(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (_app is not null)
                await _app.StopAsync();
        }
        catch (AggregateException ex)
        {
            // A reproduced race inside workflow-core 3.14.0's OWN teardown sequence, not this
            // repo's code: Host.StopAsync() -> WorkflowsInitializer.StopAsync() ->
            // WorkflowHost.Stop() -> LifeCycleEventPublisher.Stop()/QueueConsumer.Stop(), which
            // under system load can throw ObjectDisposedException or NullReferenceException
            // depending on exactly which internal field a still-mid-flight background worker task
            // races against. Host.ForeachService wraps every IHostedService.StopAsync() failure in
            // an AggregateException, which is the only thing narrowly caught here.
            //
            // Reproduced directly across multiple SkeletonAppFactory-backed tests (BootSmokeTests,
            // WalkingSkeletonTests) on short-lived host lifecycles (start, one request, stop) --
            // exactly the shape a test factory has and a long-running production host does not.
            // CLAUDE.md's hard rule is never fork workflow-core, so patching the library's own
            // Stop() sequence is not on the table; this is a teardown-only failure -- by the time
            // DisposeAsync runs, the calling test's own assertions have already executed and
            // independently passed or failed, so letting a teardown race fail the test on top of
            // that would conflate "the test's behavior was wrong" with "workflow-core's Stop() lost
            // a race under load". Logged (not silently dropped) so a genuinely NEW teardown failure
            // mode is still visible in test output.
            Console.Error.WriteLine(
                $"MongoAppFactory teardown: ignored a known workflow-core Stop() race: {ex}");
        }
        finally
        {
            if (_app is not null)
                await _app.DisposeAsync();
        }

        await ((IAsyncLifetime)_mongo).DisposeAsync();
    }
}
