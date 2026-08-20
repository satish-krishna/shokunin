using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.IntegrationTests;

public class BootSmokeTests
{
    [Fact]
    public async Task Host_boots_and_answers_liveness()
    {
        // The Workflows module (Task 2) now registers unconditionally at chassis boot and fails
        // fast without Workflows:ConnectionString, so a bare WebApplicationFactory<Program> (no
        // config) can no longer build the host -- every boot needs a real Mongo, even for the
        // plain liveness check. SkeletonAppFactory supplies that against an ephemeral instance.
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
}
