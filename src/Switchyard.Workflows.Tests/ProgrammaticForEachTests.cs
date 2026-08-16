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
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Primitives;
using Xunit;

namespace Switchyard.Workflows.Tests;

public partial class ProgrammaticForEachTests
{
    [Fact]
    public async Task Sequential_foreach_runs_body_once_per_jmespath_item_then_continues()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<ForEachItemProbe>();
        services.AddTransient<AfterLoopStep>();

        var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var binder = new JmesPathBinder();

        var id = "programmatic-foreach-sequential";
        registry.RegisterWorkflow(BuildForEachDefinition(id, binder, runParallel: false, collectionExpression: "items"));

        host.Start();
        try
        {
            var data = new JObject { ["items"] = new JArray("a", "b", "c") };
            var workflowId = await host.StartWorkflow(id, data);
            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Should().HaveCount(4);                    // 3 items + the after-marker
            sink.Recorded.Take(3).Select(t => t?.ToString())
                .Should().Equal("a", "b", "c");                    // correct context.Item per iteration, in order
            sink.Recorded[3].Should().Be("__after__");             // the loop continued past
        }
        finally
        {
            host.Stop();
        }
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string workflowId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(workflowId);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated) return instance;
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("Workflow instance was never persisted.");
    }
}

public interface IItemSink
{
    void Record(object? item);
    IReadOnlyList<object?> Recorded { get; }
}

public sealed class ListItemSink : IItemSink
{
    private readonly object _gate = new();
    private readonly List<object?> _items = new();
    public void Record(object? item) { lock (_gate) { _items.Add(item); } }
    public IReadOnlyList<object?> Recorded { get { lock (_gate) { return _items.ToArray(); } } }
}

public sealed class ForEachItemProbe : StepBodyAsync
{
    private readonly IItemSink _sink;
    public ForEachItemProbe(IItemSink sink) => _sink = sink;
    public override Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        _sink.Record(context.Item);                 // the per-item JToken from Foreach's Branch
        return Task.FromResult(ExecutionResult.Next());
    }
}

public sealed class AfterLoopStep : StepBodyAsync
{
    private readonly IItemSink _sink;
    public AfterLoopStep(IItemSink sink) => _sink = sink;
    public override Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        _sink.Record("__after__");
        return Task.FromResult(ExecutionResult.Next());
    }
}

public partial class ProgrammaticForEachTests
{
    // The NOVEL wiring under test: Foreach.Collection sourced from a JMESPath Select over the JObject,
    // NOT a Dynamic-LINQ property expression. If any public API rejects this multi-node source lambda,
    // THIS is the wall — record which call threw in the findings note.
    private static WorkflowDefinition BuildForEachDefinition(
        string id, IPathBinder binder, bool runParallel, string collectionExpression)
    {
        var definition = new WorkflowDefinition { Id = id, Version = 1, DataType = typeof(JObject) };

        var foreachStep = new WorkflowStep<Foreach> { Id = 0, Name = "ForEach", ExternalId = "ForEach" };

        // Collection source: (object data) => (IEnumerable)binder.Select((JObject)data, "items")
        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(binder, typeof(IPathBinder)),
            selectMethod,
            Expression.Convert(dataParam, typeof(JObject)),
            Expression.Constant(collectionExpression, typeof(string)));
        var collectionSource = Expression.Lambda(Expression.Convert(selectCall, typeof(IEnumerable)), dataParam);
        var collectionTarget = (Expression<Func<Foreach, IEnumerable>>)(x => x.Collection);
        foreachStep.Inputs.Add(new MemberMapParameter(collectionSource, collectionTarget));

        AddConstantObjectInput(foreachStep, typeof(Foreach), nameof(Foreach.RunParallel), runParallel);

        foreachStep.Children.Add(1);                          // body's first step id (the probe)
        foreachStep.Outcomes.Add(new ValueOutcome            // post-loop Next() -> after-step (leaf shape)
        {
            Value = (Expression<Func<object, object>>)(_ => null!),
            NextStep = 2,
            ExternalNextStepId = "After",
        });

        var probe = new WorkflowStep<ForEachItemProbe> { Id = 1, Name = "Probe", ExternalId = "Probe" };
        var after = new WorkflowStep<AfterLoopStep> { Id = 2, Name = "After", ExternalId = "After" };

        definition.Steps.Add(foreachStep);
        definition.Steps.Add(probe);
        definition.Steps.Add(after);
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
