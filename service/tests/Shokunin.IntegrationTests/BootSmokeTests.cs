using System;
using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.Mongo;
using Shokunin.Persistence.Mongo;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.IntegrationTests;

public class BootSmokeTests
{
    /// <summary>
    /// HostComposition.ConfigureServices now throws at startup when Security:Authority is absent
    /// (this slice's whole point -- a host that cannot name its identity provider must fail loudly
    /// rather than boot with authentication quietly disabled), so every factory in this file needs
    /// a value to construct at all. A placeholder is enough: none of these tests send a bearer
    /// token, so metadata is never actually fetched from this address; a real Keycloak instance
    /// (see AuthenticationTests, CurrentUserTests) is reserved for tests that exercise
    /// authentication itself. It MUST be https, though: JwtBearerHandler validates its
    /// MetadataAddress against RequireHttpsMetadata on every request's InitializeHandlerAsync --
    /// before UseAuthorization ever runs, so this fires even for an AllowAnonymous route like
    /// /health/live -- and throws synchronously if the scheme is http. Postgres-backed
    /// SkeletonAppFactory tests never hit this because WebApplicationFactory<Program> defaults its
    /// hosting environment to Development, which sets RequireHttpsMetadata false; MongoAppFactory
    /// builds its own WebApplicationBuilder with no environment override, so it defaults to
    /// Production and RequireHttpsMetadata true. Reproduced directly: an http placeholder here 500s
    /// every Mongo-backed test in this file, including the anonymous liveness check.
    /// </summary>
    private const string PlaceholderAuthority = "https://localhost/realms/boot-smoke-placeholder";

    [Fact]
    public async Task Host_boots_and_answers_liveness()
    {
        // The composition root (Program.cs) reads Workflows:ConnectionString eagerly and fails
        // fast without it, so a bare WebApplicationFactory<Program> (no config) can no longer
        // build the host -- every boot needs a real Postgres, even for the plain liveness check.
        // SkeletonAppFactory supplies that against a Testcontainers instance.
        //
        // Deliberately NOT `await using`: SkeletonAppFactory's IAsyncLifetime.DisposeAsync()
        // (called explicitly below) already calls the base WebApplicationFactory's own
        // IAsyncDisposable.DisposeAsync() internally -- pairing that with `await using` on top
        // disposes the factory TWICE. That double dispose is a real, reproduced flake: the
        // second WorkflowHost.Stop() call can race the first and throw ObjectDisposedException
        // on an already-completed LifeCycleEventPublisher BlockingCollection. One explicit
        // dispose, in `finally`, is both correct and sufficient (mirrors TriageWorkflowTests and
        // InProcessKataLauncherTests, neither of which uses `await using` on this factory type).
        var factory = new SkeletonAppFactory { Authority = PlaceholderAuthority };
        await ((Xunit.IAsyncLifetime)factory).InitializeAsync();
        try
        {
            var client = factory.CreateClient();

            var response = await client.GetAsync("/health/live");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await ((Xunit.IAsyncLifetime)factory).DisposeAsync();
        }
    }

    [Fact]
    public async Task Host_boots_with_workflows_module_and_starts_the_workflow_host()
    {
        // See the sibling test's remarks on why this is NOT `await using`.
        var factory = new SkeletonAppFactory { Authority = PlaceholderAuthority };
        await ((Xunit.IAsyncLifetime)factory).InitializeAsync();
        try
        {
            // Forces the host to build (ValidateOnBuild/ValidateScopes) and run hosted services,
            // including WorkflowsInitializer.StartAsync -> host.Start().
            var client = factory.CreateClient();
            var live = await client.GetAsync("/health/live");
            live.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

            // The library contract resolved and workflow-core registered its host.
            factory.Services.GetService<IWorkflowHost>().Should().NotBeNull();
        }
        finally
        {
            await ((Xunit.IAsyncLifetime)factory).DisposeAsync();
        }
    }

    [Fact]
    public async Task The_host_boots_on_Mongo_and_serves_health()
    {
        var factory = new MongoAppFactory { Authority = PlaceholderAuthority };
        await factory.InitializeAsync();
        try
        {
            var client = factory.CreateClient();

            var response = await client.GetAsync("/health/live");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_Mongo_host_composes_the_Mongo_stores()
    {
        var factory = new MongoAppFactory { Authority = PlaceholderAuthority };
        await factory.InitializeAsync();
        try
        {
            _ = factory.CreateClient();
            using var scope = factory.Services.CreateScope();

            scope.ServiceProvider.GetRequiredService<IEntityStore>().Should().BeOfType<MongoEntityStore>();
            scope.ServiceProvider.GetRequiredService<IDefinitionStore>().Should().BeOfType<MongoDefinitionStore>();
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_host_resolves_the_statechart_dispatcher()
    {
        // See the first test's remarks on why this is NOT `await using`.
        var factory = new SkeletonAppFactory { Authority = PlaceholderAuthority };
        await ((Xunit.IAsyncLifetime)factory).InitializeAsync();
        try
        {
            _ = factory.CreateClient();

            factory.Services.GetRequiredService<IStatechartDispatcher>().Should().NotBeNull();
            factory.Services.GetRequiredService<StatechartCatalog>().Should().NotBeNull();
            AssertStatechartWorkflowsRegistered(factory.Services);
        }
        finally
        {
            await ((Xunit.IAsyncLifetime)factory).DisposeAsync();
        }
    }

    [Fact]
    public async Task The_Mongo_host_resolves_the_statechart_dispatcher()
    {
        var factory = new MongoAppFactory { Authority = PlaceholderAuthority };
        await factory.InitializeAsync();
        try
        {
            _ = factory.CreateClient();

            factory.Services.GetRequiredService<IStatechartDispatcher>().Should().NotBeNull();
            factory.Services.GetRequiredService<StatechartCatalog>().Should().NotBeNull();
            AssertStatechartWorkflowsRegistered(factory.Services);
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_empty_authority_throws_at_startup_just_like_a_missing_one()
    {
        // HostComposition.ConfigureServices used to guard Security:Authority with `??`, which only
        // ever caught null -- and the deployed appsettings.json ships the key present but EMPTY
        // (deliberately, so a deployment fails on a missing VALUE rather than a missing SECTION).
        // The guard is now string.IsNullOrWhiteSpace, which this fact proves directly.
        // MongoAppFactory sets builder.Configuration["Security:Authority"] directly from this
        // Authority property, so "" here reproduces exactly what a deployment that never overrides
        // the shipped empty key looks like -- not the "key absent entirely" case the old `??` guard
        // already covered.
        var factory = new MongoAppFactory { Authority = "" };
        try
        {
            var act = async () => await factory.InitializeAsync();

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Security:Authority*");
        }
        finally
        {
            // InitializeAsync starts the ephemeral mongod before HostComposition.ConfigureServices
            // runs, so it must still be torn down even though the throw means _app never got built.
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_empty_audience_throws_at_startup_just_like_a_missing_authority()
    {
        // Whole-branch review, Finding 4: Security:Audience used to fall back to "account" when
        // absent, which is not a safe default -- it is the value every Keycloak client-scope default
        // hands out on every realm, so the fallback validated nothing. Audience is now required with
        // the same null-or-whitespace guard as Authority, and MongoAppFactory's default Audience
        // ("shokunin-api") is overridden here to prove the guard actually fires.
        var factory = new MongoAppFactory { Authority = PlaceholderAuthority, Audience = "" };
        try
        {
            var act = async () => await factory.InitializeAsync();

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Security:Audience*");
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    /// <summary>
    /// All three hand-built statechart workflow definitions must be registered on a booted host.
    /// The two escalation definitions are the ones a missing registration hides: EnterStateStep arms
    /// them on entry to any deadline-bearing state, from inside an ErrorBehavior.Terminate step that
    /// runs after the transition's write has already committed, so their absence is a silent stall
    /// rather than a failed request.
    /// </summary>
    private static void AssertStatechartWorkflowsRegistered(IServiceProvider services)
    {
        var registry = services.GetRequiredService<IWorkflowRegistry>();

        // GetDefinition(id, version) is workflow-core 3.14.0's only lookup on IWorkflowRegistry; it
        // returns null for an unregistered id rather than throwing. Every one of these definitions
        // is built with Version = 1.
        registry.GetDefinition(TransitionWorkflow.Id, 1).Should().NotBeNull();
        registry.GetDefinition(EscalationTimerWorkflow.Id, 1).Should().NotBeNull();
        registry.GetDefinition(EscalationBridgeWorkflow.Id, 1).Should().NotBeNull();
    }
}
