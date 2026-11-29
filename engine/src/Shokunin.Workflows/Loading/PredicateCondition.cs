using System;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;

namespace Shokunin.Workflows.Loading;

/// <summary>
/// Wires an `if`/`while` boolean predicate onto a stock If/While primitive's `bool Condition`.
/// The source lambda evaluates the predicate over the <see cref="JsonObject"/> Data and converts
/// the result to a bool via <see cref="ToBool"/>, which THROWS on any non-boolean resolution --
/// combined with the container step's ErrorBehavior=Terminate, a malformed predicate ends the
/// instance Terminated (never silent-false, never uncapped retry).
/// </summary>
internal static class PredicateCondition
{
    public static bool ToBool(PathSelection selection, string workflowId, string stepId, string expr)
    {
        if (selection.Found
            && selection.Value is JsonValue value
            && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetValue<bool>();
        }

        var describe = !selection.Found || selection.Value is null
            ? "no match (null)"
            : $"a {selection.Value.GetValueKind()} ('{selection.Value.ToJsonString()}')";
        throw new InvalidOperationException(
            $"Workflow '{workflowId}': step '{stepId}' condition '{expr}' resolved to {describe}, " +
            "not a boolean. An if/while predicate must resolve to a JSON boolean.");
    }

    // (object data) => PredicateCondition.ToBool(binder.Select((JsonObject)data, expr), wf, stepId, expr)
    public static LambdaExpression BuildSource(IPathBinder binder, string workflowId, string stepId, string expr)
    {
        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var toBoolMethod = typeof(PredicateCondition).GetMethod(nameof(ToBool))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(binder, typeof(IPathBinder)),
            selectMethod,
            Expression.Convert(dataParam, typeof(JsonObject)),
            Expression.Constant(expr, typeof(string)));
        var toBoolCall = Expression.Call(
            toBoolMethod, selectCall,
            Expression.Constant(workflowId, typeof(string)),
            Expression.Constant(stepId, typeof(string)),
            Expression.Constant(expr, typeof(string)));
        return Expression.Lambda(toBoolCall, dataParam);
    }
}
