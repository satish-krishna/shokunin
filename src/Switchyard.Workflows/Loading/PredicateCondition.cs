using System;
using System.Linq.Expressions;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// Wires an `if`/`while` boolean predicate onto a stock If/While primitive's `bool Condition`.
/// The source lambda evaluates the predicate over the JObject Data and converts the result to a
/// bool via <see cref="ToBool"/>, which THROWS on any non-boolean resolution -- combined with the
/// container step's ErrorBehavior=Terminate, a malformed predicate ends the instance Terminated
/// (never silent-false, never uncapped retry).
/// </summary>
internal static class PredicateCondition
{
    public static bool ToBool(JToken? token, string workflowId, string stepId, string expr)
    {
        if (token is JValue { Type: JTokenType.Boolean } value)
        {
            return (bool)value.Value!;
        }

        var describe = token is null ? "no match (null)" : $"a {token.Type} ('{token}')";
        throw new InvalidOperationException(
            $"Workflow '{workflowId}': step '{stepId}' condition '{expr}' resolved to {describe}, " +
            "not a boolean. An if/while predicate must resolve to a JSON boolean.");
    }

    // (object data) => PredicateCondition.ToBool(binder.Select((JObject)data, expr), wf, stepId, expr)
    public static LambdaExpression BuildSource(IPathBinder binder, string workflowId, string stepId, string expr)
    {
        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var toBoolMethod = typeof(PredicateCondition).GetMethod(nameof(ToBool))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(binder, typeof(IPathBinder)),
            selectMethod,
            Expression.Convert(dataParam, typeof(JObject)),
            Expression.Constant(expr, typeof(string)));
        var toBoolCall = Expression.Call(
            toBoolMethod, selectCall,
            Expression.Constant(workflowId, typeof(string)),
            Expression.Constant(stepId, typeof(string)),
            Expression.Constant(expr, typeof(string)));
        return Expression.Lambda(toBoolCall, dataParam);
    }
}
