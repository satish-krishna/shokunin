using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Slice 2 Task 4: one host, two definitions. Before the catalog rewire this was structurally
/// impossible -- <see cref="StatechartDispatcher"/>, <see cref="ApplyTransitionStep"/>, and
/// <see cref="EnterStateStep"/> each took an injected <see cref="StatechartDefinition"/>, so a host
/// ran exactly one statechart. Each entity now carries its own (definitionId, definitionVersion)
/// pin, written once at Create, and every later transition resolves that exact version through
/// <see cref="StatechartCatalog"/> (ADR-0031).
/// </summary>
public abstract class MultiDefinitionDispatchTests
{
    /// <summary>One isolated database on whichever provider the concrete subclass names.</summary>
    protected abstract IStatechartBackend NewBackend();

    private const string ChartA = """
{
  "entityType": "alpha",
  "version": 1,
  "initial": "start",
  "states": {
    "start": { "on": { "go": [ { "to": "x" } ] } },
    "x": { "terminal": true }
  }
}
""";

    private const string ChartB = """
{
  "entityType": "beta",
  "version": 1,
  "initial": "start",
  "states": {
    "start": { "on": { "go": [ { "to": "y" } ] } },
    "y": { "terminal": true }
  }
}
""";

    private sealed class TwoChartResolver : IDefinitionTextResolver
    {
        public Task<string?> Resolve(string definitionId, int version, CancellationToken ct) =>
            Task.FromResult<string?>(definitionId switch
            {
                "chart-a" => ChartA,
                "chart-b" => ChartB,
                _ => null,
            });
    }

    /// <summary>Does nothing. Neither chart declares an activity; this only satisfies the
    /// constructor dependency.</summary>
    private sealed class NoopActivityLauncher : IActivityLauncher
    {
        public Task Launch(string activityId, EntityInstance entity) => Task.CompletedTask;
    }

    private static ServiceProvider BuildHost(IStatechartBackend backend)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        backend.AddPersistence(services, pollInterval: TimeSpan.FromMilliseconds(250));

        var binder = new BinderRegistry().Resolve("jmespath");
        services.AddSingleton(binder);
        services.AddSingleton<StatechartLoader>();
        services.AddSingleton<IDefinitionTextResolver, TwoChartResolver>();
        services.AddSingleton(sp => new StatechartCatalog(
            sp.GetRequiredService<IDefinitionTextResolver>(),
            sp.GetRequiredService<StatechartLoader>(),
            binder));

        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IActivityLauncher, NoopActivityLauncher>();
        services.AddSingleton<IEntityLock, InMemoryEntityLock>();
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        // Every hand-built, DI-dependent step type TransitionWorkflow references MUST be registered
        // explicitly, or workflow-core silently stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Two_entities_on_different_definitions_each_transition_by_their_own_definition()
    {
        var backend = NewBackend();
        using var provider = BuildHost(backend);

        await backend.InitializeSchema(provider);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

        registry.RegisterWorkflow(TransitionWorkflow.Build());
        host.Start();
        try
        {
            await dispatcher.Create("a1", "chart-a", 1, new JsonObject());
            await dispatcher.Create("b1", "chart-b", 1, new JsonObject());

            // The SAME event type, routed differently by each entity's own pinned definition.
            await dispatcher.Dispatch("a1", new StateEvent("go"));
            await dispatcher.Dispatch("b1", new StateEvent("go"));

            using var checkScope = provider.CreateScope();
            var store = checkScope.ServiceProvider.GetRequiredService<IEntityStore>();
            store.Load("a1")!.State.Should().Be("x");
            store.Load("a1")!.EntityType.Should().Be("alpha");
            store.Load("b1")!.State.Should().Be("y");
            store.Load("b1")!.EntityType.Should().Be("beta");
        }
        finally
        {
            host.Stop();
        }
    }
}

public class PostgresMultiDefinitionDispatchTests : MultiDefinitionDispatchTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresMultiDefinitionDispatchTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new PostgresBackend(_fixture);
}

public class MongoMultiDefinitionDispatchTests : MultiDefinitionDispatchTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoMultiDefinitionDispatchTests(MongoFixture fixture) => _fixture = fixture;

    protected override IStatechartBackend NewBackend() => new MongoBackend(_fixture);
}
