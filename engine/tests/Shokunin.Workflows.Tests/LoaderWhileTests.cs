using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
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
/// Tests for <see cref="ShokuninDefinitionLoader"/>'s <c>while</c> container shape (Task 3 of the
/// while/if loader ports): an unbounded loop wrapping a stock
/// <see cref="WorkflowCore.Primitives.While"/> <see cref="WorkflowStep{TStepBody}"/>. Proves the
/// loop-exits-when-a-data-mutating-body-flips-the-predicate behavior, the always-continues-to-`next`
/// shape once the predicate is false, and the terminate-on-non-bool-predicate safety net (ADR-0009:
/// never a silent uncapped-retry stall).
/// </summary>
/// <remarks>
/// Reconciled against <c>LoaderIfTests</c>/<c>LoaderForeachTests</c>' established
/// per-file-private-helper pattern (<see cref="BuildLoader"/>/<see cref="WaitForCompletionOrTimeout"/>
/// -- no shared harness exists in this repo). Reuses the existing <see cref="IItemSink"/>/
/// <see cref="ListItemSink"/>/<see cref="Unit"/> test scaffolding from <c>SchemaStepItemModeTests</c>,
/// but defines its OWN body/marker step types below (distinct names from <c>LoaderIfTests</c>'s
/// <c>RecordIfBodyStep</c>/<c>AfterIfStep</c>): a while body is PLAIN (<c>SchemaStep&lt;JsonObject,
/// JsonObject&gt;</c> for the data-mutating counter, whole-document bind and write-back), never
/// item-mode.
/// </remarks>
public class LoaderWhileTests
{
    private const string WhileJson = """
    {
      "id": "counter", "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "inputLanguage": "jmespath",
      "steps": [
        { "id": "loop", "stepType": "while", "while": "count < `3`",
          "do": [ { "id": "inc", "stepType": "IncrementCountStep" } ],
          "next": "done" },
        { "id": "done", "stepType": "AfterLoopStep" }
      ]
    }
    """;

    [Fact]
    public async Task While_loops_until_a_data_mutating_body_flips_the_predicate()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<IncrementCountStep>();
        services.AddTransient<AfterLoopStep>();
        var provider = services.BuildServiceProvider();

        var loader = BuildLoader(provider,
            ("IncrementCountStep", typeof(IncrementCountStep)), ("AfterLoopStep", typeof(AfterLoopStep)));
        var definition = loader.Load(WhileJson);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JsonObject { ["count"] = 0 };
            var wfId = await host.StartWorkflow("counter", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(15));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)instance.Data)["count"]!.GetValue<int>().Should().Be(3); // body ran exactly 3x then predicate false
            sink.Recorded.Count(x => (string)x == "tick").Should().Be(3);
            sink.Recorded.Should().Contain("__after__"); // continues to `next` once the loop exits
        }
        finally { host.Stop(); }
    }

    [Fact]
    public async Task While_terminates_when_predicate_is_not_boolean()
    {
        const string json = """
        {
          "id": "bad-predicate", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "inputLanguage": "jmespath",
          "steps": [
            { "id": "loop", "stepType": "while", "while": "count",
              "do": [ { "id": "inc", "stepType": "IncrementCountStep" } ],
              "next": "done" },
            { "id": "done", "stepType": "AfterLoopStep" }
          ]
        }
        """;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        services.AddSingleton<IItemSink>(new ListItemSink());
        services.AddTransient<IncrementCountStep>();
        services.AddTransient<AfterLoopStep>();
        var provider = services.BuildServiceProvider();
        var loader = BuildLoader(provider,
            ("IncrementCountStep", typeof(IncrementCountStep)), ("AfterLoopStep", typeof(AfterLoopStep)));
        var definition = loader.Load(json);
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JsonObject { ["count"] = 42 }; // a number, not a boolean
            var wfId = await host.StartWorkflow("bad-predicate", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Terminated);
        }
        finally { host.Stop(); }
    }

    [Fact]
    public void Load_throws_when_while_step_declares_a_non_while_stepType()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "loop", "stepType": "NotWhile", "while": "count < `3`",
              "do": [ { "id": "inc", "stepType": "IncrementCountStep" } ] }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider(), ("IncrementCountStep", typeof(IncrementCountStep)));
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*stepType must be the literal 'while'*");
    }

    [Fact]
    public void Load_throws_when_while_expression_is_empty()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "loop", "stepType": "while", "while": "",
              "do": [ { "id": "inc", "stepType": "IncrementCountStep" } ] }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider(), ("IncrementCountStep", typeof(IncrementCountStep)));
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*empty 'while' expression*");
    }

    [Fact]
    public void Load_throws_when_do_body_is_empty()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "loop", "stepType": "while", "while": "count < `3`", "do": [] }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider());
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*empty 'do' body*");
    }

    [Fact]
    public void Load_throws_when_while_body_declares_a_nested_container()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "loop", "stepType": "while", "while": "count < `3`",
              "do": [ { "id": "inner", "stepType": "while", "while": "true",
                        "do": [ { "id": "inc", "stepType": "IncrementCountStep" } ] } ] }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider(), ("IncrementCountStep", typeof(IncrementCountStep)));
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*nested containers are not supported*");
    }

    [Fact]
    public void Load_throws_when_a_while_body_step_routes_outside_its_own_do_list()
    {
        const string json = """
        {
          "id": "bad", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "loop", "stepType": "while", "while": "count < `3`",
              "do": [ { "id": "inc", "stepType": "IncrementCountStep", "next": "done" } ] },
            { "id": "done", "stepType": "AfterLoopStep" }
          ]
        }
        """;
        var loader = BuildLoader(BuildProvider(),
            ("IncrementCountStep", typeof(IncrementCountStep)), ("AfterLoopStep", typeof(AfterLoopStep)));
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*routing out of the body is not supported*");
    }

    /// <summary>
    /// Reconciled against <c>LoaderForeachTests.BuildLoader</c>'s established pattern:
    /// <see cref="StepTypeRegistry"/> is constructed with its full name-to-Type map up front, and the
    /// <see cref="ShokuninDefinitionLoader"/> constructor's arg order is (stepTypes,
    /// stepErrorPolicyStore, schemaProvider, binderRegistry, serviceProviderIsService).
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
/// A Data-mutating while-body step, test-local: reads the whole document as <see cref="CountDto"/>
/// (null <see cref="Steps.SchemaStep{TInput,TOutput}.InputPath"/> -- whole-document bind, per
/// <c>IPathBinder.Select</c>'s null/empty convention) and writes the incremented result back merged
/// at root (null <see cref="Steps.SchemaStep{TInput,TOutput}.OutputPath"/> -- NOT the literal
/// <c>"$"</c>, which <c>SchemaStep.WriteOutput</c>'s <c>ParseSimpleLocationPath</c> rejects as a bare
/// root; merge-at-root is the null/omitted-OutputPath convention). This mutation is what makes the
/// `while` loop terminate: each iteration increments <c>count</c> in Data, and the re-evaluated
/// predicate (<c>count &lt; `3`</c>) eventually goes false.
/// </summary>
/// <remarks>
/// <see cref="JsonProperty"/>("count") pins the WRITE-side JSON key to lowercase <c>count</c> --
/// <c>SchemaStep.WriteOutput</c>'s root merge (<c>JsonObject.FromObject(output)</c>) serializes with
/// Newtonsoft's DEFAULT contract resolver, which is case-PRESERVING on write (unlike its
/// case-INSENSITIVE match on read via <c>token.ToObject&lt;TInput&gt;()</c>): without this attribute
/// the property would serialize as PascalCase <c>"Count"</c>, merging a SECOND sibling key into Data
/// alongside the original lowercase <c>"count"</c> the while predicate reads -- silently decoupling
/// the write from the read the predicate re-evaluates, which free-runs the loop until the test's
/// timeout (empirically confirmed while developing this test: ~150 body iterations in a 15s/100ms-poll
/// budget, <c>count</c> stuck at 0 throughout).
/// </remarks>
public sealed class CountDto
{
    public int Count { get; set; }
}

public sealed class IncrementCountStep : SchemaStep<CountDto, CountDto>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("IncrementCountStep", "Test step IncrementCountStep.", "Test");

    private readonly IItemSink _sink;
    public IncrementCountStep(IItemSink sink) => _sink = sink;
    protected override Task<CountDto> Execute(CountDto input, IStepExecutionContext ctx)
    {
        _sink.Record("tick");
        return Task.FromResult(new CountDto { Count = input.Count + 1 });
    }
}

/// <summary>
/// A PLAIN marker step for the while container's `next` continuation -- proves the container
/// advances past itself once the loop's condition finally evaluates false, rather than dead-ending.
/// </summary>
public sealed class AfterLoopStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("AfterLoopStep", "Test step AfterLoopStep.", "Test");

    private readonly IItemSink _sink;
    public AfterLoopStep(IItemSink sink) => _sink = sink;
    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
    {
        _sink.Record("__after__");
        return Task.FromResult(Unit.Value);
    }
}
