using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Shokunin.Auth.LocalToken;
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.Hosting.Persistence.FileSystem;
using Shokunin.Studio.AspNetCore;
using Xunit;

namespace Shokunin.Studio.AspNetCore.Tests;

public sealed class ShokuninStudioHostingTests : IDisposable
{
    private readonly string _tempRoot;

    public ShokuninStudioHostingTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "shokunin-studio-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private string CreateSampleAssetsDir()
    {
        var dir = Path.Combine(_tempRoot, "ui-dist");
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "index.html"),
            """
            <!doctype html>
            <html>
            <head>
              <meta charset="utf-8">
              <title>Shokunin Studio</title>
              <base href="/">
            </head>
            <body><app-root></app-root></body>
            </html>
            """);
        File.WriteAllText(Path.Combine(dir, "main-ABCD1234.js"), "console.log('shokunin-studio');");
        File.WriteAllText(Path.Combine(dir, "styles-EFGH5678.css"), "body { color: white; }");
        return dir;
    }

    private async Task<WebApplication> BuildTestAppAsync(
        string studioBasePath,
        string? routePrefix = null,
        string? physicalAssetsPath = null,
        bool configureEmbedded = false)
    {
        var dataDir = Path.Combine(_tempRoot, "data-" + Guid.NewGuid().ToString("N"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        builder.AddShokuninWeb(shokunin =>
        {
            shokunin
                .UseFileSystemPersistence(dataDir)
                .UseLocalTokenAuth("test-loopback-token-0123456789abcdef", actor: "user:test")
                .ConfigureWeb(web =>
                {
                    if (configureEmbedded)
                    {
                        web.ConfigureForEmbeddedApp(routePrefix: routePrefix);
                    }
                    else
                    {
                        web.MapApiDocs = false;
                        web.RoutePrefix = routePrefix;
                    }
                })
                .AddShokuninStudio(studioBasePath, opts =>
                {
                    opts.PhysicalAssetsPath = physicalAssetsPath;
                    opts.HostLabel = "Test Shokunin Host";
                });
        });

        var app = builder.Build();
        await app.InitializeShokuninSchemaAsync();

        if (configureEmbedded)
        {
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapShokuninEndpoints();
        }
        else
        {
            app.UseShokuninHost();
        }

        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task AddShokuninStudio_serves_rewritten_index_assets_and_spa_fallback_under_basePath()
    {
        var assetsDir = CreateSampleAssetsDir();
        await using var app = await BuildTestAppAsync("/studio", physicalAssetsPath: assetsDir);
        using var client = app.GetTestClient();

        // /studio redirects to /studio/ so relative base-href assets resolve cleanly.
        var redirectResp = await client.GetAsync("/studio");
        redirectResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        redirectResp.Headers.Location?.ToString().Should().Be("/studio/");

        // /studio/ serves rewritten index.html with <base href="/studio/"> and boot config.
        var indexResp = await client.GetAsync("/studio/");
        indexResp.StatusCode.Should().Be(HttpStatusCode.OK);
        indexResp.Content.Headers.ContentType?.MediaType.Should().Be("text/html");
        indexResp.Headers.CacheControl?.NoCache.Should().BeTrue();
        var html = await indexResp.Content.ReadAsStringAsync();
        html.Should().Contain("<base href=\"/studio/\">");
        html.Should().Contain("window.__SHOKUNIN_STUDIO_CONFIG__=");
        html.Should().Contain("\"apiBaseUrl\":\"\"");
        html.Should().Contain("\"hostLabel\":\"Test Shokunin Host\"");
        html.Should().Contain("\"basePath\":\"/studio\"");

        // Deep SPA routes return index.html (200 OK).
        var spaResp = await client.GetAsync("/studio/entities");
        spaResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await spaResp.Content.ReadAsStringAsync()).Should().Contain("<base href=\"/studio/\">");

        // Hashed JS/CSS assets serve with proper MIME types and immutable caching.
        var jsResp = await client.GetAsync("/studio/main-ABCD1234.js");
        jsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        jsResp.Content.Headers.ContentType?.MediaType.Should().Be("text/javascript");
        jsResp.Headers.CacheControl?.ToString().Should().Contain("immutable");
        (await jsResp.Content.ReadAsStringAsync()).Should().Contain("shokunin-studio");

        var cssResp = await client.GetAsync("/studio/styles-EFGH5678.css");
        cssResp.StatusCode.Should().Be(HttpStatusCode.OK);
        cssResp.Content.Headers.ContentType?.MediaType.Should().Be("text/css");

        // Missing file extensions return 404 rather than HTML fallback.
        var missingJs = await client.GetAsync("/studio/missing-chunk.js");
        missingJs.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // API endpoints remain strictly authenticated under default-deny FallbackPolicy.
        var unauthApi = await client.GetAsync("/v1/definitions");
        unauthApi.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AddShokuninStudio_inherits_embedded_route_prefix_into_apiBaseUrl()
    {
        var assetsDir = CreateSampleAssetsDir();
        await using var app = await BuildTestAppAsync(
            studioBasePath: "/ops/studio",
            routePrefix: "shokunin",
            physicalAssetsPath: assetsDir,
            configureEmbedded: true);
        using var client = app.GetTestClient();

        var indexResp = await client.GetAsync("/ops/studio/");
        indexResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await indexResp.Content.ReadAsStringAsync();
        html.Should().Contain("<base href=\"/ops/studio/\">");
        html.Should().Contain("\"apiBaseUrl\":\"/shokunin\"");
        html.Should().Contain("\"basePath\":\"/ops/studio\"");
    }

    [Fact]
    public async Task AddShokuninStudio_supports_mounting_at_root_without_shadowing_api_or_health()
    {
        var assetsDir = CreateSampleAssetsDir();
        await using var app = await BuildTestAppAsync("/", physicalAssetsPath: assetsDir);
        using var client = app.GetTestClient();

        var indexResp = await client.GetAsync("/");
        indexResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await indexResp.Content.ReadAsStringAsync()).Should().Contain("<base href=\"/\">");

        // Health endpoint still resolves ahead of root catch-all.
        var healthResp = await client.GetAsync("/health/live");
        healthResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // API route still resolves ahead of root catch-all (returns 401 rather than index.html).
        var apiResp = await client.GetAsync("/v1/definitions");
        apiResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public void MapShokuninStudio_is_idempotent_when_called_after_UseShokuninHost()
    {
        var dataDir = Path.Combine(_tempRoot, "data-idempotent");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.AddShokuninWeb(shokunin =>
        {
            shokunin
                .UseFileSystemPersistence(dataDir)
                .UseLocalTokenAuth("test-loopback-token-0123456789abcdef", actor: "user:test")
                .ConfigureWeb(web => web.MapApiDocs = false)
                .AddShokuninStudio("/studio");
        });

        using var app = builder.Build();
        app.UseShokuninHost();

        var act = () => app.MapShokuninStudio();
        act.Should().NotThrow();
    }

    [Fact]
    public async Task AddShokuninStudio_serves_embedded_assembly_bundle_without_physical_path()
    {
        await using var app = await BuildTestAppAsync("/studio", physicalAssetsPath: null);
        using var client = app.GetTestClient();

        var indexResp = await client.GetAsync("/studio/");
        indexResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await indexResp.Content.ReadAsStringAsync();
        html.Should().Contain("<base href=\"/studio/\">");
        html.Should().Contain("window.__SHOKUNIN_STUDIO_CONFIG__=");
        html.Should().Contain("Shokunin Studio");
    }
}
