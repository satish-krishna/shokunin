using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shokunin.Host;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Boots <c>Shokunin.Host</c>'s real <see cref="HostComposition"/> over a real Postgres container
/// (Testcontainers), mirroring <see cref="MongoAppFactory"/> and <see cref="FileSystemAppFactory"/>.
/// </summary>
public class SkeletonAppFactory : IAsyncLifetime
{
    /// <summary>Reused rather than reinvented (Task 8 ruling) -- the same Testcontainers-backed
    /// Postgres fixture pattern <c>PostgresTriageDecisionStoreTests</c> already uses.</summary>
    private readonly PostgresFixture _postgres = new();

    private WebApplication? _app;

    public string ConnectionString => _postgres.ConnectionString;

    public IServiceProvider Services =>
        _app?.Services ?? throw new InvalidOperationException("InitializeAsync() must be called first.");

    /// <summary>Set before InitializeAsync. Defaults to the dev realm authority so tests that do
    /// not authenticate (such as <see cref="SchemaBootstrapTests"/>) still satisfy
    /// <see cref="HostComposition"/>'s required-authority guard.</summary>
    public string? Authority { get; init; } = "http://localhost:8080/realms/shokunin";

    /// <summary>Set before InitializeAsync. HostComposition.ConfigureServices requires
    /// Security:Audience unconditionally (whole-branch review, Finding 4), so every factory needs a
    /// value even when no test in the class ever sends a token. Defaults to "shokunin-api", the
    /// audience the dev realm's shokunin-api client scope stamps onto every token it mints
    /// (tools/keycloak/setup-realm.sh).</summary>
    public string Audience { get; init; } = "shokunin-api";

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_postgres).InitializeAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Environment.EnvironmentName = Environments.Development;

        builder.Configuration["Security:Authority"] = Authority;
        builder.Configuration["Security:Audience"] = Audience;

        // Drops the default Windows EventLog logging provider. Not a workflow-core workaround --
        // ASP.NET Core's own generic host adds it by default on Windows, and it is what turns a
        // caught, transient background-poller failure into a process-crashing unhandled exception
        // here: workflow-core's own RunnablePoller runs on a raw ThreadPool callback (not an awaited
        // Task), and its "Stop background tasks" completing does not guarantee an already-dispatched
        // poll iteration has actually returned -- tearing down this factory's Postgres container
        // (DisposeAsync, right after host stop) can race a straggler iteration, which then throws a
        // transient Npgsql exception. Console/Debug do not have this failure mode.
        builder.Logging.ClearProviders().AddConsole().AddDebug();

        var selection = new PersistenceSelection(
            PersistenceProvider.Postgres, _postgres.ConnectionString, DatabaseName: null);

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
            // CLAUDE.md's hard rule is never fork workflow-core, so patching the library's own
            // Stop() sequence is not on the table; this is a teardown-only failure -- logged (not
            // silently dropped) so a genuinely NEW teardown failure mode is still visible in output.
            Console.Error.WriteLine(
                $"SkeletonAppFactory teardown: ignored a known workflow-core Stop() race: {ex}");
        }
        finally
        {
            if (_app is not null)
                await _app.DisposeAsync();
        }

        await ((IAsyncLifetime)_postgres).DisposeAsync();
    }
}
