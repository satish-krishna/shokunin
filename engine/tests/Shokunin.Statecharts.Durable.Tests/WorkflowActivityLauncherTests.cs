using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 3 of the activity-spine slice -- proves <see cref="WorkflowActivityLauncher"/> is a real,
/// working <see cref="IActivityLauncher"/>: calling <see cref="WorkflowActivityLauncher.Launch"/>
/// actually starts the named activity (Task 2's <c>build-wf</c> fixture) as its own durable
/// workflow-core instance, seeded with the entity's id/data and stamped with the
/// <see cref="ActivityConventions.BuildReference"/> reference -- observed via
/// <see cref="IPersistenceProvider.GetWorkflowInstances"/>, not an internal counter, per this repo's
/// "assert observable behavior" rule. No dispatcher, no <c>TransitionResolver</c>, no statechart
/// definition is needed here -- this is the launcher in isolation, mirroring
/// <c>FeatureActivityDefinitionTests</c>' loader-only host plus <c>DurableTransitionTests</c>'
/// <c>IActivityLauncher</c> registration.
/// </summary>
public class WorkflowActivityLauncherTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public WorkflowActivityLauncherTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>
    /// Loader plumbing (for <c>build-wf</c>'s <c>emit-outcome</c> stepType) plus
    /// <see cref="WorkflowActivityLauncher"/> registered as <see cref="IActivityLauncher"/> -- mirrors
    /// <see cref="FeatureActivityDefinitionTests.BuildHost"/>, with the launcher added. No statechart
    /// durable plumbing (<c>TransitionResolver</c>/<c>StatechartDefinition</c>) is needed: this test
    /// drives the launcher directly, not through <c>EnterStateStep</c>.
    /// </summary>
    private static ServiceProvider BuildHost(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["emit-outcome"] = typeof(EmitOutcomeStep),
        }));
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<StepErrorPolicyEnforcer>();
        services.AddTransient<EmitOutcomeStep>();

        services.AddSingleton<IActivityLauncher, WorkflowActivityLauncher>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Small local bounded-poll helper, per the brief's ambiguity resolution: not a shared
    /// utility, mirrors the polling shape in <c>spikes/ActivityCompletionDetectionSpikeTests.cs</c>.
    /// Loops <see cref="IPersistenceProvider.GetWorkflowInstances"/> until <paramref name="predicate"/>
    /// matches one instance or <paramref name="timeout"/> elapses.</summary>
    private static async Task<WorkflowInstance?> PollForInstance(
        IPersistenceProvider persistence, Func<WorkflowInstance, bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var instances = await persistence.GetWorkflowInstances(null, null, null, null, 0, 100);
            var match = instances.FirstOrDefault(predicate);
            if (match is not null)
            {
                return match;
            }
            await Task.Delay(100);
        }
        return null;
    }

    [Fact]
    public async Task Launch_starts_the_activity_seeded_and_referenced_with_entity_and_epoch()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);
        using var provider = BuildHost(connectionString);
        using (var schemaScope = provider.CreateScope())
        {
            await new EfSchemaInitializer<StatechartDbContext>(
                schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>(), StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var launcher = provider.GetRequiredService<IActivityLauncher>();

        registry.RegisterWorkflow(loader.Load(File.ReadAllText(Path.Combine("fixtures", "build-wf.json"))));

        host.Start();
        try
        {
            var entity = new EntityInstance
            {
                Id = "f1",
                EntityType = "feature",
                DefinitionId = "test-def",
                DefinitionVersion = 1,
                State = "build",
                Status = EntityStatus.InProgress,
                Data = new JsonObject { ["title"] = "x" },
                Seq = 3,
                CreatedUtc = DateTime.UtcNow,
            };

            await launcher.Launch("build-wf", entity);

            var inst = await PollForInstance(
                persistence,
                r => r.WorkflowDefinitionId == "build-wf" && r.Reference == "activity:f1:3",
                TestTimeouts.ToFinish(TimeSpan.FromSeconds(15)));

            inst.Should().NotBeNull();
            var seed = inst!.Data.Should().BeOfType<JsonObject>().Subject;
            seed["entityId"]!.GetValue<string>().Should().Be("f1");
        }
        finally
        {
            host.Stop();
        }
    }
}
