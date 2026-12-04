using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Tests for <see cref="ShokuninDefinitionLoader"/>'s <c>parallel</c> container shape (Task 2 of
/// the parallel loader port): a multi-branch fan-out wrapping a stock
/// <see cref="WorkflowCore.Primitives.Sequence"/> <see cref="WorkflowStep{TStepBody}"/> whose
/// <c>Children</c> hold each branch's first step id -- N children = N concurrent branch pointers.
/// Proves all branch steps run, the container joins and continues to <c>next</c>, and branch steps
/// are side-effect-only (bind-from-Data, <see cref="SchemaStepOutputMode.Discarded"/>, no write-back).
/// </summary>
/// <remarks>
/// Reconciled against <c>LoaderIfTests</c>/<c>LoaderWhileTests</c>' established per-file-private-helper
/// pattern (<see cref="BuildLoader"/>/<see cref="WaitForCompletionOrTimeout"/> -- no shared harness
/// exists in this repo). Reuses the existing <see cref="IItemSink"/>/<see cref="ListItemSink"/>/
/// <see cref="Unit"/> test scaffolding from <c>SchemaStepItemModeTests</c>, but defines its OWN
/// body/marker step types below (distinct names from the if/while test files): <c>MarkStep</c>/
/// <c>AfterStep</c> are PLAIN <c>SchemaStep&lt;JsonObject, Unit&gt;</c>s (whole-document bind, no
/// write-back -- a parallel branch step is side-effect-only, unlike an if/while body which may write
/// Data).
/// </remarks>
public class LoaderParallelTests
{
    private const string ParallelJson = """
    {
      "id": "fan", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "inputLanguage": "jmespath",
      "steps": [
        { "id": "par", "stepType": "parallel", "branches": [
            [ { "id": "b1", "stepType": "MarkStep" } ],
            [ { "id": "b2a", "stepType": "MarkStep", "next": "b2b" }, { "id": "b2b", "stepType": "MarkStep" } ]
          ], "next": "done" },
        { "id": "done", "stepType": "AfterStep" }
      ]
    }
    """;

    [Fact]
    public async Task Parallel_runs_all_branch_steps_joins_and_continues_without_mutating_data()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<MarkStep>();
        services.AddTransient<AfterStep>();
        var provider = services.BuildServiceProvider();

        var loader = BuildLoader(provider, ("MarkStep", typeof(MarkStep)), ("AfterStep", typeof(AfterStep)));
        var definition = loader.Load(ParallelJson);
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JsonObject { ["untouched"] = "x" };
            var wfId = await host.StartWorkflow("fan", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(15));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            // all 3 branch steps ran (b1, b2a, b2b), plus the after-marker
            sink.Recorded.Where(x => x as string == "mark").Should().HaveCount(3);
            sink.Recorded.Should().Contain("__after__");
            // side-effect-only: branches did not write Data
            ((JsonObject)instance.Data).Select(p => p.Key).Should().Equal("untouched");
        }
        finally { host.Stop(); }
    }

    [Fact]
    public void Load_throws_when_parallel_step_declares_a_non_parallel_stepType()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "par", "stepType": "NotParallel", "branches": [ [ { "id": "b1", "stepType": "MarkStep" } ] ] }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider(), ("MarkStep", typeof(MarkStep)));
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*stepType must be the literal 'parallel'*");
    }

    [Fact]
    public void Load_throws_when_parallel_container_declares_outcomes()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "par", "stepType": "parallel", "outcomeFrom": "x", "outcomes": { "a": "done" },
              "branches": [ [ { "id": "b1", "stepType": "MarkStep" } ] ] },
            { "id": "done", "stepType": "MarkStep" }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider(), ("MarkStep", typeof(MarkStep)));
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*parallel*not a branch point*");
    }

    [Fact]
    public void Load_throws_when_branches_is_empty()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "par", "stepType": "parallel", "branches": [] }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider());
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*must declare at least one branch*");
    }

    [Fact]
    public void Load_throws_when_a_branch_is_empty()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "par", "stepType": "parallel", "branches": [ [] ] }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider());
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*every branch must declare at least one step*");
    }

    [Fact]
    public void Load_throws_when_a_branch_step_declares_a_nested_container()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "par", "stepType": "parallel", "branches": [
                [ { "id": "b1", "stepType": "while", "while": "true",
                    "do": [ { "id": "inner", "stepType": "MarkStep" } ] } ]
              ] }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider(), ("MarkStep", typeof(MarkStep)));
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*declares a nested container*");
    }

    [Fact]
    public void Load_throws_when_a_branch_step_declares_outcomes()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "par", "stepType": "parallel", "branches": [
                [ { "id": "b1", "stepType": "MarkStep", "outcomeFrom": "x", "outcomes": { "a": "b1" } } ]
              ] }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider(), ("MarkStep", typeof(MarkStep)));
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*leaf-only (no branching inside a branch)*");
    }

    [Fact]
    public void Load_throws_when_a_branch_step_declares_outputPath()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "par", "stepType": "parallel", "branches": [
                [ { "id": "b1", "stepType": "MarkStep", "outputPath": "x" } ]
              ] }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider(), ("MarkStep", typeof(MarkStep)));
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*side-effect-only and must not write output back*");
    }

    /// <summary>
    /// Reconciled against <c>LoaderIfTests.BuildLoader</c>/<c>LoaderWhileTests.BuildLoader</c>'s
    /// established pattern: <see cref="StepTypeRegistry"/> is constructed with its full
    /// name-to-Type map up front, and the <see cref="ShokuninDefinitionLoader"/> constructor's arg
    /// order is (stepTypes, stepErrorPolicyStore, schemaProvider, binderRegistry,
    /// serviceProviderIsService).
    /// </summary>
    private static ShokuninDefinitionLoader BuildLoader(
        IServiceProvider provider, params (string name, Type type)[] stepTypes)
    {
        var registry = new StepTypeRegistry(stepTypes.ToDictionary(t => t.name, t => t.type));
        return new ShokuninDefinitionLoader(
            registry,
            new StepErrorPolicyStore(),
            new StepSchemaProvider(),
            new BinderRegistry(),
            provider.GetRequiredService<IServiceProviderIsService>());
    }

    private static IServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        return services.BuildServiceProvider();
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string id, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(id);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated) return instance;
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("never persisted");
    }
}

/// <summary>
/// A PLAIN (whole-document-bound) parallel-branch step, test-local: records that it ran into the
/// shared <see cref="IItemSink"/> harness. Deliberately NOT item-mode -- a parallel branch step never
/// sets <c>BindsFromItem</c> (contrast the foreach body steps in <c>LoaderForeachTests</c>); it binds
/// from Data (read-only) and its output is discarded (<see cref="SchemaStepOutputMode.Discarded"/> is
/// applied by <see cref="Shokunin.Workflows.Loading.Shapes.ParallelStrategy"/>, not here).
/// </summary>
public sealed class MarkStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkStep", "Test step MarkStep.", "Test");

    private readonly IItemSink _sink;
    public MarkStep(IItemSink sink) => _sink = sink;
    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
    {
        _sink.Record("mark");
        return Task.FromResult(Unit.Value);
    }
}

/// <summary>
/// A PLAIN marker step for the parallel container's `next` continuation -- proves the container
/// joins all branches and advances past itself rather than dead-ending.
/// </summary>
public sealed class AfterStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("AfterStep", "Test step AfterStep.", "Test");

    private readonly IItemSink _sink;
    public AfterStep(IItemSink sink) => _sink = sink;
    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
    {
        _sink.Record("__after__");
        return Task.FromResult(Unit.Value);
    }
}
