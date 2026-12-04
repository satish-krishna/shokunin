using System;
using System.Collections.Generic;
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
/// Tests for <see cref="ShokuninDefinitionLoader"/>'s <c>if</c> container shape (Task 2 of the
/// while/if loader ports): a then-only conditional wrapping a stock
/// <see cref="WorkflowCore.Primitives.If"/> <see cref="WorkflowStep{TStepBody}"/>. Proves the
/// true/false run-or-skip behavior, the always-continues-to-`next` shape, and the
/// terminate-on-non-bool-predicate safety net (ADR-0009: never a silent uncapped-retry stall).
/// </summary>
/// <remarks>
/// Reconciled against <c>LoaderForeachTests</c>' established loader-construction pattern
/// (<see cref="BuildLoader"/>/<see cref="WaitForCompletionOrTimeout"/> are per-file private
/// helpers, not a shared harness -- none exists in this repo). Reuses the existing
/// <see cref="IItemSink"/>/<see cref="ListItemSink"/>/<see cref="Unit"/> test scaffolding from
/// <c>SchemaStepItemModeTests</c> rather than redefining it, but defines its OWN body/marker step
/// types below: <c>RecordItemStep</c> (from that same file) is ITEM-mode
/// (<c>SchemaStep&lt;ItemDto, Unit&gt;</c> bound via <c>BindsFromItem</c>), which an if body never
/// sets -- unsuitable here. <c>RecordIfBodyStep</c>/<c>AfterIfStep</c> below are PLAIN
/// <c>SchemaStep&lt;JsonObject, Unit&gt;</c>s (whole-document bind, the shape an if/while body and its
/// `next` continuation actually get).
/// </remarks>
public class LoaderIfTests
{
    private const string IfJson = """
    {
      "id": "maybe", "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "inputLanguage": "jmespath",
      "steps": [
        { "id": "gate", "stepType": "if", "if": "run", "do": [ { "id": "body", "stepType": "RecordIfBodyStep" } ], "next": "done" },
        { "id": "done", "stepType": "AfterIfStep" }
      ]
    }
    """;

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task If_runs_body_when_true_and_skips_when_false(bool run, int expectedBodyRuns)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<RecordIfBodyStep>();
        services.AddTransient<AfterIfStep>();
        var provider = services.BuildServiceProvider();

        var loader = BuildLoader(provider,
            ("RecordIfBodyStep", typeof(RecordIfBodyStep)), ("AfterIfStep", typeof(AfterIfStep)));
        var definition = loader.Load(IfJson);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JsonObject { ["run"] = run };
            var wfId = await host.StartWorkflow("maybe", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Where(x => (string)x != "__after__").Should().HaveCount(expectedBodyRuns);
            sink.Recorded.Should().Contain("__after__"); // continues to `next` either way
        }
        finally { host.Stop(); }
    }

    [Fact]
    public async Task If_terminates_when_predicate_is_not_boolean()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        services.AddSingleton<IItemSink>(new ListItemSink());
        services.AddTransient<RecordIfBodyStep>();
        services.AddTransient<AfterIfStep>();
        var provider = services.BuildServiceProvider();
        var loader = BuildLoader(provider,
            ("RecordIfBodyStep", typeof(RecordIfBodyStep)), ("AfterIfStep", typeof(AfterIfStep)));
        var definition = loader.Load(IfJson);
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JsonObject { ["run"] = 42 }; // a number, not a boolean
            var wfId = await host.StartWorkflow("maybe", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Terminated);
        }
        finally { host.Stop(); }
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
/// A PLAIN (whole-document-bound) if-body step, test-local, minimal: records that it ran into the
/// shared <see cref="IItemSink"/> harness. Deliberately NOT item-mode -- an if/while body never sets
/// <c>BindsFromItem</c> (contrast the foreach body steps in <c>LoaderForeachTests</c>), so
/// <c>RecordItemStep</c> (bound from <c>ctx.Item</c>) is the wrong shape for this container.
/// </summary>
public sealed class RecordIfBodyStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("RecordIfBodyStep", "Test step RecordIfBodyStep.", "Test");

    private readonly IItemSink _sink;
    public RecordIfBodyStep(IItemSink sink) => _sink = sink;
    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
    {
        _sink.Record("body");
        return Task.FromResult(Unit.Value);
    }
}

/// <summary>
/// A PLAIN marker step for the if container's `next` continuation -- proves the container always
/// advances past itself (true or false) rather than dead-ending when the predicate is false.
/// </summary>
public sealed class AfterIfStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("AfterIfStep", "Test step AfterIfStep.", "Test");

    private readonly IItemSink _sink;
    public AfterIfStep(IItemSink sink) => _sink = sink;
    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
    {
        _sink.Record("__after__");
        return Task.FromResult(Unit.Value);
    }
}
