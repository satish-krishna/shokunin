using System;
using System.IO;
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
/// Boots <c>Shokunin.Host</c>'s real <see cref="HostComposition"/> over the FileSystem provider and
/// loopback-only local token authorization, with no Postgres, Mongo, or Keycloak.
/// </summary>
public sealed class FileSystemAppFactory : IAsyncLifetime
{
    private readonly bool _ownsDirectory;
    private WebApplication? _app;

    public FileSystemAppFactory(string? rootDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            RootDirectory = Path.Combine(Path.GetTempPath(), $"shokunin_fs_host_{Guid.NewGuid():N}");
            _ownsDirectory = true;
        }
        else
        {
            RootDirectory = rootDirectory;
            _ownsDirectory = false;
        }
    }

    public string RootDirectory { get; }

    public string LocalToken { get; init; } = $"local-test-token-{Guid.NewGuid():N}";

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

        var selection = new PersistenceSelection(PersistenceProvider.FileSystem, RootDirectory, DatabaseName: null);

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
                $"FileSystemAppFactory teardown: ignored a known workflow-core Stop() race: {ex}");
        }
        finally
        {
            if (_app is not null)
                await _app.DisposeAsync();
        }

        if (_ownsDirectory && Directory.Exists(RootDirectory))
        {
            Directory.Delete(RootDirectory, recursive: true);
        }
    }
}
