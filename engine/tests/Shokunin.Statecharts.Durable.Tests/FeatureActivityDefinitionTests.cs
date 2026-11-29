using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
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
/// Task 2 of the activity-spine slice -- proves the <c>feature</c> domain's three activities
/// (<c>build-wf</c>/<c>test-wf</c>/<c>deploy-wf</c>) are REAL, registrable Shokunin workflow
/// definitions loaded from JSON via <see cref="ShokuninDefinitionLoader"/>, each running to
/// completion in isolation (no dispatcher, no bridge/launcher -- that is a later task) and each
/// emitting its deterministic-success outcome as terminal <see cref="WorkflowInstance.Data"/>
/// (<c>{ event, payload }</c>, per this class's own <see cref="EmitOutcomeStep"/>). Mechanism-
/// independent groundwork: nothing here launches these workflows FROM a statechart transition.
/// </summary>
/// <remarks>
/// Only the deterministic-success outcomes are proven here (<c>build.succeeded</c>/
/// <c>test.passed</c>/<c>deploy.succeeded</c>) -- the existing <c>ChainingActivityLauncher</c>'s
/// "build fails once, then succeeds" stateful retry loop is scripted-launcher behavior that a
/// data-only activity cannot reproduce, and stays proven by <see cref="DispatcherLifecycleTests"/>,
/// not re-proven here (see the Task 2 brief's design note).
/// </remarks>
public class FeatureActivityDefinitionTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public FeatureActivityDefinitionTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>
    /// The loader plumbing (<see cref="IBinderRegistry"/>/<see cref="IStepTypeRegistry"/>/
    /// <see cref="IStepSchemaProvider"/>/<see cref="IStepErrorPolicyStore"/>/
    /// <see cref="ShokuninDefinitionLoader"/>) plus the <c>emit-outcome</c> stepType registration and
    /// real Postgres persistence -- mirrors <see cref="DurableTransitionTests.BuildHost"/>'s loader
    /// half, scoped down to just what these leaf activity definitions need (no statechart-durable
    /// plumbing at all: these are plain workflow-core workflows, not <see cref="TransitionWorkflow"/>
    /// instances).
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

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>
    /// Drives one activity definition end to end: loads <paramref name="fixtureFileName"/>, starts it,
    /// polls to completion, and asserts the terminal Data's <c>event</c> matches
    /// <paramref name="expectedEvent"/>. Shared by all three activity cases below -- the only thing
    /// that differs per activity is the fixture file and the expected outcome event.
    /// </summary>
    private static async Task RunsAndEmitsOutcome(
        PostgresFixture fixture, string workflowId, string fixtureFileName, string expectedEvent)
    {
        var connectionString = TestDb.NewIsolatedConnectionString(fixture.ConnectionString);
        using var provider = BuildHost(connectionString);
        using (var s = provider.CreateScope())
        {
            await new EfSchemaInitializer<StatechartDbContext>(
                s.ServiceProvider.GetRequiredService<StatechartDbContext>(), StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(loader.Load(File.ReadAllText(Path.Combine("fixtures", fixtureFileName))));
        host.Start();
        try
        {
            var id = await host.StartWorkflow(workflowId, new JsonObject { ["entityId"] = "f1" });
            var instance = await Poll.UntilComplete(persistence, id, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
            instance.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)instance.Data)["event"]!.GetValue<string>().Should().Be(expectedEvent);
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Build_wf_runs_and_emits_build_succeeded_terminal_outcome()
    {
        await RunsAndEmitsOutcome(_fixture, "build-wf", "build-wf.json", "build.succeeded");
    }

    [Fact]
    public async Task Test_wf_runs_and_emits_test_passed_terminal_outcome()
    {
        await RunsAndEmitsOutcome(_fixture, "test-wf", "test-wf.json", "test.passed");
    }

    [Fact]
    public async Task Deploy_wf_runs_and_emits_deploy_succeeded_terminal_outcome()
    {
        await RunsAndEmitsOutcome(_fixture, "deploy-wf", "deploy-wf.json", "deploy.succeeded");
    }
}
