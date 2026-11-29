using System;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Loading;

/// <summary>Binds a string step-body property from either a literal or a JSONPath read from Data at
/// runtime (a path starts with '$'). Mirrors <see cref="IntervalBinding"/> but for a string, used by
/// <see cref="Shapes.WaitForStrategy"/> to wire EventKey.</summary>
internal static class EventKeyBinding
{
    public static void AddEventKey<TStepBody>(
        WorkflowStep step, string propertyName, string rawValue,
        IPathBinder binder, string workflowId, string stepId)
    {
        if (!rawValue.StartsWith("$", StringComparison.Ordinal))
        {
            StepInputs.AddConstantObjectInput(step, typeof(TStepBody), propertyName, rawValue);
            return;
        }

        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(binder, typeof(IPathBinder)), selectMethod,
            Expression.Convert(dataParam, typeof(JsonObject)),
            Expression.Constant(rawValue, typeof(string)));
        var coerceCall = Expression.Call(
            typeof(EventKeyBinding).GetMethod(nameof(Coerce))!,
            selectCall, Expression.Constant(workflowId), Expression.Constant(stepId), Expression.Constant(rawValue));
        var source = Expression.Lambda(coerceCall, dataParam);

        var property = typeof(TStepBody).GetProperty(propertyName)
            ?? throw new InvalidOperationException(
                $"Step type '{typeof(TStepBody).FullName}' has no public '{propertyName}' property to bind " +
                "the loader's event-key Input onto.");
        var stepParam = Expression.Parameter(typeof(TStepBody), "s");
        var target = Expression.Lambda(Expression.Property(stepParam, property), stepParam);
        step.Inputs.Add(new MemberMapParameter(source, target));
    }

    public static string Coerce(PathSelection selection, string workflowId, string stepId, string expr)
    {
        if (!selection.Found || selection.Value is null)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': waitFor step '{stepId}' event key path '{expr}' matched no value in Data.");
        }

        return selection.Value is JsonValue val && val.GetValueKind() == JsonValueKind.String
            ? val.GetValue<string>()
            : selection.Value.ToJsonString();
    }
}
