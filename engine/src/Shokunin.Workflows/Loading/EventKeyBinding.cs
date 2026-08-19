using System;
using System.Linq.Expressions;
using Newtonsoft.Json.Linq;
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
            Expression.Convert(dataParam, typeof(JObject)),
            Expression.Constant(rawValue, typeof(string)));
        // JToken -> string via Coerce; a null match throws a clear diagnostic at runtime.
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

    public static string Coerce(JToken? token, string workflowId, string stepId, string expr)
    {
        if (token is null || token.Type == JTokenType.Null)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': waitFor step '{stepId}' event key path '{expr}' matched no value in Data.");
        }
        return token.ToObject<string>()!;
    }
}
