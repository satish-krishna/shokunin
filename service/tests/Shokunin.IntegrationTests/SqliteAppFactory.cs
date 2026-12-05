using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shokunin.Host;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Boots <c>Shokunin.Host</c>'s real <see cref="HostComposition"/> over the SQLite provider and
/// loopback-only local token authorization, with no Postgres, Mongo, or Keycloak.
/// </summary>
public sealed class SqliteAppFactory : IAsyncLifetime
{
    private readonly bool _ownsDirectory;
    private readonly string _directory;
    private WebApplication? _app;

    public SqliteAppFactory(string? databasePath = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            _directory = Path.Combine(Path.GetTempPath(), $"shokunin_sqlite_host_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            DatabasePath = Path.Combine(_directory, "shokunin.db");
            _ownsDirectory = true;
        }
        else
        {
            DatabasePath = Path.GetFullPath(databasePath);
            _directory = Path.GetDirectoryName(DatabasePath)!;
            Directory.CreateDirectory(_directory);
            _ownsDirectory = false;
        }
    }

    public string DatabasePath { get; }

    public string LocalToken { get; init; } = $"local-sqlite-token-{Guid.NewGuid():N}";

    public string? LocalActor { get; init; }

    public Action<WebApplicationBuilder>? ConfigureBuilder { get; init; }

    public Action<IServiceProvider>? BeforeStart { get; init; }

    public IServiceProvider Services =>
        _app?.Services ?? throw new InvalidOperationException("InitializeAsync() must be called first.");

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Environment.EnvironmentName = Environments.Development;

        builder.Configuration["Security:Mode"] = "Local";
        builder.Configuration["Security:LocalToken"] = LocalToken;
        if (LocalActor is not null)
        {
            builder.Configuration["Security:LocalActor"] = LocalActor;
        }

        builder.Logging.ClearProviders().AddConsole().AddDebug();

        ConfigureBuilder?.Invoke(builder);

        var selection = new PersistenceSelection(PersistenceProvider.Sqlite, DatabasePath, DatabaseName: null);

        HostComposition.ConfigureServices(builder, selection);
        _app = builder.Build();
        await HostComposition.InitializeSchema(_app, selection);
        BeforeStart?.Invoke(_app.Services);
        HostComposition.ConfigurePipeline(_app);
        await _app.StartAsync();
    }

    public HttpClient CreateClient() =>
        (_app ?? throw new InvalidOperationException("InitializeAsync() must be called first."))
            .GetTestClient();

    public HttpClient CreateAuthenticatedClient(string? token = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token ?? LocalToken);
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
            Console.Error.WriteLine(
                $"SqliteAppFactory teardown: ignored a known workflow-core Stop() race: {ex}");
        }
        finally
        {
            if (_app is not null)
                await _app.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();

        if (_ownsDirectory && Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
