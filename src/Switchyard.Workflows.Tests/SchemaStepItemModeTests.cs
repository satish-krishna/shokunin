using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Primitives;
using Xunit;

namespace Switchyard.Workflows.Tests;

public partial class SchemaStepItemModeTests
{
    [Fact]
    public async Task Body_step_binds_each_item_as_typed_input_and_does_not_mutate_data()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<RecordItemStep>();

        var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var collection = new JArray(
            new JObject { ["Name"] = "a" },
            new JObject { ["Name"] = "b" },
            new JObject { ["Name"] = "c" });
        registry.RegisterWorkflow(BuildForeachOverConstant("item-mode", collection, runParallel: false));

        host.Start();
        try
        {
            var data = new JObject { ["untouched"] = "original" };
            var wfId = await host.StartWorkflow("item-mode", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Cast<ItemDto>().Select(d => d.Name).Should().Equal("a", "b", "c");
            ((JObject)instance.Data)["untouched"]!.Value<string>().Should().Be("original");
            ((JObject)instance.Data).Properties().Select(p => p.Name).Should().Equal("untouched");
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

public interface IItemSink
{
    void Record(object dto);
    IReadOnlyList<object> Recorded { get; }
}

public sealed class ListItemSink : IItemSink
{
    private readonly object _gate = new();
    private readonly List<object> _items = new();
    public void Record(object dto) { lock (_gate) { _items.Add(dto); } }
    public IReadOnlyList<object> Recorded { get { lock (_gate) { return _items.ToArray(); } } }
}

public sealed class ItemDto { public string Name { get; set; } = ""; }

public sealed record Unit { public static readonly Unit Value = new(); }

public sealed class RecordItemStep : SchemaStep<ItemDto, Unit>
{
    private readonly IItemSink _sink;
    public RecordItemStep(IItemSink sink) => _sink = sink;
    protected override Task<Unit> Execute(ItemDto input, IStepExecutionContext ctx)
    {
        _sink.Record(input);
        return Task.FromResult(Unit.Value);
    }
}

public partial class SchemaStepItemModeTests
{
    // Foreach(constant collection) -> body RecordItemStep(BindsFromItem, Discarded).
    private static WorkflowDefinition BuildForeachOverConstant(string id, JArray collection, bool runParallel)
    {
        var definition = new WorkflowDefinition { Id = id, Version = 1, DataType = typeof(JObject) };

        var foreachStep = new WorkflowStep<Foreach> { Id = 0, Name = "ForEach", ExternalId = "ForEach" };
        AddConstantObjectInput(foreachStep, typeof(Foreach), nameof(Foreach.Collection), collection);
        AddConstantObjectInput(foreachStep, typeof(Foreach), nameof(Foreach.RunParallel), runParallel);
        foreachStep.Children.Add(1);
        // No post-loop `next`: the loop is the whole workflow, so the container needs no outcome.

        var body = new WorkflowStep<RecordItemStep> { Id = 1, Name = "Record", ExternalId = "Record" };
        AddConstantObjectInput(body, typeof(RecordItemStep), nameof(SchemaStep<object, object>.Binder), new JsonPathBinder());
        AddConstantObjectInput(body, typeof(RecordItemStep), nameof(SchemaStep<object, object>.BindsFromItem), true);
        AddConstantObjectInput(body, typeof(RecordItemStep), nameof(SchemaStep<object, object>.OutputMode), SchemaStepOutputMode.Discarded);

        definition.Steps.Add(foreachStep);
        definition.Steps.Add(body);
        return definition;
    }

    private static void AddConstantObjectInput(WorkflowStep step, Type bodyType, string propertyName, object value)
    {
        var property = bodyType.GetProperty(propertyName)!;
        var stepParam = Expression.Parameter(bodyType, "step");
        var target = Expression.Lambda(Expression.Property(stepParam, property), stepParam);
        var dataParam = Expression.Parameter(typeof(object), "data");
        var source = Expression.Lambda(Expression.Constant(value, typeof(object)), dataParam);
        step.Inputs.Add(new MemberMapParameter(source, target));
    }
}
