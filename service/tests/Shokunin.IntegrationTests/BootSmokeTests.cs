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
        var factory = new SkeletonAppFactory();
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
        var factory = new SkeletonAppFactory();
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
        var factory = new MongoAppFactory();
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
        var factory = new MongoAppFactory();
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
        var factory = new SkeletonAppFactory();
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
        var factory = new MongoAppFactory();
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
