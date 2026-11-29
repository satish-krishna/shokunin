using System;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Loading;

/// <summary>
/// Wires a timer primitive's TimeSpan interval property (e.g. <c>Delay.Period</c>,
/// <c>Recur.Interval</c>) from a JSON string that is EITHER a literal TimeSpan (parsed and
/// range-checked at load time) OR a binder path resolved at runtime. The runtime path mirrors
/// <see cref="PredicateCondition"/>: a bad resolution throws, and the timer step's
/// <c>ErrorBehavior=Terminate</c> (set by the container-shape strategies that call
/// <see cref="AddInterval{TStepBody}"/>) turns that throw into a workflow termination, never a
/// retry -- native workflow-core's own default is uncapped Retry (ADR-0009's trap), which a bad
/// interval must never fall into.
/// </summary>
internal static class IntervalBinding
{
    /// <summary>Coerces a resolved selection to a non-negative TimeSpan, throwing (=> Terminate) otherwise.</summary>
    public static TimeSpan ToTimeSpan(PathSelection selection, string workflowId, string stepId, string expr)
    {
        if (!selection.Found || selection.Value is null)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepId}' interval '{expr}' resolved to no match (null). " +
                "A timer interval must resolve to a TimeSpan.");
        }

        var raw = selection.Value is JsonValue val && val.GetValueKind() == JsonValueKind.String
            ? val.GetValue<string>()
            : selection.Value.ToJsonString();
        if (!TryParseInterval(raw, out var span))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepId}' interval '{expr}' resolved to '{raw}', " +
                "which is not a parseable TimeSpan.");
        }

        if (span < TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepId}' interval '{expr}' resolved to a negative " +
                $"TimeSpan ('{raw}'). A timer interval must be non-negative.");
        }

        return span;
    }

    /// <summary>
    /// Builds the runtime-delegate source lambda: <c>(object data) =>
    /// IntervalBinding.ToTimeSpan(binder.Select((JsonObject)data, expr), workflowId, stepId, expr)</c>.
    /// </summary>
    public static LambdaExpression BuildSource(IPathBinder binder, string workflowId, string stepId, string expr)
    {
        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var toTimeSpanMethod = typeof(IntervalBinding).GetMethod(nameof(ToTimeSpan))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(binder, typeof(IPathBinder)),
            selectMethod,
            Expression.Convert(dataParam, typeof(JsonObject)),
            Expression.Constant(expr, typeof(string)));
        var toTimeSpanCall = Expression.Call(
            toTimeSpanMethod, selectCall,
            Expression.Constant(workflowId, typeof(string)),
            Expression.Constant(stepId, typeof(string)),
            Expression.Constant(expr, typeof(string)));
        return Expression.Lambda(toTimeSpanCall, dataParam);
    }

    /// <summary>
    /// Adds the interval Input onto <paramref name="step"/>. Literal (<see cref="TimeSpan.TryParse(string?,out TimeSpan)"/>
    /// succeeds) => a constant Input via <see cref="StepInputs.AddConstantObjectInput"/>, with a
    /// load-time non-negative check (fail fast, before the workflow ever runs). Otherwise => a
    /// runtime binder-path delegate built by <see cref="BuildSource"/>.
    /// </summary>
    public static void AddInterval<TStepBody>(
        WorkflowStep step, string propertyName, string rawValue,
        IPathBinder binder, string workflowId, string stepId)
    {
        if (TryParseInterval(rawValue, out var literal))
        {
            if (literal < TimeSpan.Zero)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{stepId}' interval '{rawValue}' is a negative TimeSpan. " +
                    "A timer interval must be non-negative.");
            }

            StepInputs.AddConstantObjectInput(step, typeof(TStepBody), propertyName, literal);
            return;
        }

        var source = BuildSource(binder, workflowId, stepId, rawValue);

        var property = typeof(TStepBody).GetProperty(propertyName)
            ?? throw new InvalidOperationException(
                $"Step type '{typeof(TStepBody).FullName}' has no public '{propertyName}' property to bind " +
                "the loader's interval Input onto.");

        var stepParam = Expression.Parameter(typeof(TStepBody), "s");
        var target = Expression.Lambda(Expression.Property(stepParam, property), stepParam);

        step.Inputs.Add(new MemberMapParameter(source, target));
    }

    // Tries .NET TimeSpan format first, then ISO-8601 duration (XmlConvert).
    private static bool TryParseInterval(string? raw, out TimeSpan span)
    {
        if (raw is null) { span = default; return false; }
        if (TimeSpan.TryParse(raw, out span)) return true;
        try { span = System.Xml.XmlConvert.ToTimeSpan(raw); return true; }
        catch (FormatException) { span = default; return false; }
    }
}
