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
/// Tests for <see cref="ShokuninDefinitionLoader"/>'s third step shape: a <c>foreach</c>
/// container. Proves the loader parses a JSON <c>foreach</c>/<c>do</c>/<c>runParallel</c> step into a
/// stock <see cref="WorkflowCore.Primitives.Foreach"/> <see cref="WorkflowStep{TStepBody}"/> whose
/// <c>Collection</c> is wired via the workflow's resolved <see cref="IPathBinder"/> reading the parent
/// document, with body steps built as normal <c>SchemaStep</c>s carrying
/// <c>BindsFromItem=true</c>/<c>OutputMode=Discarded</c> (Task 1) -- driven end-to-end (in-memory
/// persistence) for both sequential and parallel iteration, reusing Task 1's
/// <see cref="IItemSink"/>/<see cref="RecordItemStep"/> test harness rather than redefining it.
/// </summary>
public class LoaderForeachTests
{
    private const string ForeachJson = """
    {
      "id": "notify-each",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        {
          "id": "loop",
          "stepType": "foreach",
          "foreach": "$.items",
          "runParallel": false,
          "do": [
            { "id": "record", "stepType": "RecordItemStep" }
          ]
        }
      ]
    }
    """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loads_foreach_from_json_binds_items_typed_and_leaves_data_unmutated(bool runParallel)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<RecordItemStep>();
        var provider = services.BuildServiceProvider();

        var loader = BuildLoader(provider, ("RecordItemStep", typeof(RecordItemStep)));
        var json = ForeachJson.Replace("\"runParallel\": false", $"\"runParallel\": {runParallel.ToString().ToLowerInvariant()}");
        var definition = loader.Load(json);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject { ["Name"] = "a" }, new JsonObject { ["Name"] = "b" }),
                ["untouched"] = "original",
            };
            var wfId = await host.StartWorkflow("notify-each", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Cast<ItemDto>().Select(d => d.Name).OrderBy(n => n).Should().Equal("a", "b");
            ((JsonObject)instance.Data)["untouched"]!.GetValue<string>().Should().Be("original");
        }
        finally
        {
            host.Stop();
        }
    }

    /// <summary>
    /// Reconciled against <c>LoaderLeafTests</c>/<c>LoaderBranchingTests</c>' established
    /// loader-construction pattern: <see cref="StepTypeRegistry"/> is constructed with its full
    /// name-to-Type map up front (no parameterless constructor / no <c>Register</c> method exists),
    /// and the <see cref="ShokuninDefinitionLoader"/> constructor's arg order is
    /// (stepTypes, stepErrorPolicyStore, schemaProvider, binderRegistry, serviceProviderIsService).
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

    /// <summary>
    /// Fix 1 (whole-branch review): an EMPTY array at the foreach expression must iterate zero
    /// times, not crash. Before the <c>Expression.Coalesce</c> fix, <c>Foreach.Collection</c> was
    /// wired as a bare <c>Expression.Convert(selectCall, typeof(IEnumerable))</c> -- for an empty
    /// JSON array this already selects a non-null, empty <see cref="JsonArray"/>, so this particular
    /// case does not by itself prove the bug; it is included for completeness/regression coverage
    /// alongside the absent-key case below, which DOES reproduce the crash.
    /// </summary>
    [Fact]
    public async Task Loads_foreach_over_empty_array_iterates_zero_times()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<RecordItemStep>();
        var provider = services.BuildServiceProvider();

        var loader = BuildLoader(provider, ("RecordItemStep", typeof(RecordItemStep)));
        var definition = loader.Load(ForeachJson);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JsonObject
            {
                ["items"] = new JsonArray(),
                ["untouched"] = "original",
            };
            var wfId = await host.StartWorkflow("notify-each", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Should().BeEmpty();
            ((JsonObject)instance.Data)["untouched"]!.GetValue<string>().Should().Be("original");
        }
        finally
        {
            host.Stop();
        }
    }

    /// <summary>
    /// Fix 1 (whole-branch review), HIGHEST PRIORITY: an ABSENT collection key (no <c>items</c> in
    /// Data at all) must ALSO iterate zero times, not crash. Both binders return C# <c>null</c> for
    /// a no-match path at runtime -- before the fix, <c>Foreach.Collection</c> was wired as a bare
    /// <c>Expression.Convert(selectCall, typeof(IEnumerable))</c>, so a null selection made
    /// <c>Collection</c> itself null, and stock <c>Foreach.Run</c>'s <c>Collection.Cast&lt;object&gt;()</c>
    /// throws a <see cref="NullReferenceException"/> -- which, with no <c>onError</c> declared, runs
    /// under native workflow-core's UNCAPPED retry (ADR-0009): a silent stall, never
    /// <see cref="WorkflowStatus.Complete"/>, never <see cref="WorkflowStatus.Terminated"/>.
    /// </summary>
    [Fact]
    public async Task Loads_foreach_over_absent_key_iterates_zero_times()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<RecordItemStep>();
        var provider = services.BuildServiceProvider();

        var loader = BuildLoader(provider, ("RecordItemStep", typeof(RecordItemStep)));
        var definition = loader.Load(ForeachJson);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            // No "items" key at all -- absent, not merely empty.
            var data = new JsonObject
            {
                ["untouched"] = "original",
            };
            var wfId = await host.StartWorkflow("notify-each", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Should().BeEmpty();
            ((JsonObject)instance.Data)["untouched"]!.GetValue<string>().Should().Be("original");
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // Fix 3 (whole-branch review): a multi-step body chain ([stepA (next: stepB), stepB]) was
    // implemented (Children[0] + body-internal `next` chaining, exactly like top-level leaf
    // routing) but only ever exercised by a single-step body. This proves BOTH body steps actually
    // fire for EVERY item, IN ORDER (stepA before stepB, per item), for both runParallel false and
    // true.
    // ------------------------------------------------------------------------------------------

    private const string TwoStepBodyJson = """
    {
      "id": "notify-each-chain",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        {
          "id": "loop",
          "stepType": "foreach",
          "foreach": "$.items",
          "runParallel": false,
          "do": [
            { "id": "recordA", "stepType": "RecordItemStepA", "next": "recordB" },
            { "id": "recordB", "stepType": "RecordItemStepB" }
          ]
        }
      ]
    }
    """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loads_foreach_with_two_step_body_chain_runs_both_steps_per_item_in_order(bool runParallel)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<RecordItemStepA>();
        services.AddTransient<RecordItemStepB>();
        var provider = services.BuildServiceProvider();

        var loader = BuildLoader(
            provider, ("RecordItemStepA", typeof(RecordItemStepA)), ("RecordItemStepB", typeof(RecordItemStepB)));
        var json = TwoStepBodyJson.Replace(
            "\"runParallel\": false", $"\"runParallel\": {runParallel.ToString().ToLowerInvariant()}");
        var definition = loader.Load(json);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JsonObject
            {
                ["items"] = new JsonArray(
                    new JsonObject { ["Name"] = "a" }, new JsonObject { ["Name"] = "b" }, new JsonObject { ["Name"] = "c" }),
            };
            var wfId = await host.StartWorkflow("notify-each-chain", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);

            var recorded = sink.Recorded.Cast<string>().ToList();

            // Both body steps fired for every item -- six total markers, one A and one B per item.
            recorded.Should().HaveCount(6);
            recorded.Should().BeEquivalentTo(new[] { "A:a", "B:a", "A:b", "B:b", "A:c", "B:c" });

            // stepA before stepB, per item -- B only becomes runnable once its predecessor pointer
            // (A, for that same item) has completed, so this holds regardless of runParallel and
            // regardless of any interleaving BETWEEN different items' chains.
            foreach (var name in new[] { "a", "b", "c" })
            {
                recorded.IndexOf($"A:{name}").Should().BeLessThan(
                    recorded.IndexOf($"B:{name}"), $"stepA must run before stepB for item '{name}'");
            }
        }
        finally
        {
            host.Stop();
        }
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
/// Fix 3 (whole-branch review): a second/third body-step type, minimal and test-local, purely so a
/// two-step body chain ([stepA (next: stepB), stepB]) has two DISTINGUISHABLE side effects to
/// assert on (an ordered "A:&lt;name&gt;"/"B:&lt;name&gt;" marker per item) -- reusing the existing
/// <see cref="IItemSink"/>/<see cref="ItemDto"/>/<see cref="Unit"/> harness from
/// <c>SchemaStepItemModeTests</c> rather than redefining it.
/// </summary>
public sealed class RecordItemStepA : SchemaStep<ItemDto, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("RecordItemStepA", "Test step RecordItemStepA.", "Test");

    private readonly IItemSink _sink;
    public RecordItemStepA(IItemSink sink) => _sink = sink;
    protected override Task<Unit> Execute(ItemDto input, IStepExecutionContext ctx)
    {
        _sink.Record($"A:{input.Name}");
        return Task.FromResult(Unit.Value);
    }
}

/// <summary>See <see cref="RecordItemStepA"/>.</summary>
public sealed class RecordItemStepB : SchemaStep<ItemDto, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("RecordItemStepB", "Test step RecordItemStepB.", "Test");

    private readonly IItemSink _sink;
    public RecordItemStepB(IItemSink sink) => _sink = sink;
    protected override Task<Unit> Execute(ItemDto input, IStepExecutionContext ctx)
    {
        _sink.Record($"B:{input.Name}");
        return Task.FromResult(Unit.Value);
    }
}
