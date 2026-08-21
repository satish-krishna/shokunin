using System;
using System.Linq.Expressions;
using Newtonsoft.Json.Linq;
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
    /// <summary>Coerces a resolved token to a non-negative TimeSpan, throwing (=> Terminate) otherwise.</summary>
    public static TimeSpan ToTimeSpan(JToken? token, string workflowId, string stepId, string expr)
    {
        if (token is null || token.Type == JTokenType.Null)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepId}' interval '{expr}' resolved to no match (null). " +
                "A timer interval must resolve to a TimeSpan.");
        }

        var raw = token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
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
    /// IntervalBinding.ToTimeSpan(binder.Select((JObject)data, expr), workflowId, stepId, expr)</c>.
    /// Mirrors <see cref="PredicateCondition.BuildSource"/>'s exact shape -- same binder-Select-over-
    /// JObject wiring, generalized from <see cref="PredicateCondition.ToBool"/> to <see cref="ToTimeSpan"/>.
    /// </summary>
    public static LambdaExpression BuildSource(IPathBinder binder, string workflowId, string stepId, string expr)
    {
        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var toTimeSpanMethod = typeof(IntervalBinding).GetMethod(nameof(ToTimeSpan))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(binder, typeof(IPathBinder)),
            selectMethod,
            Expression.Convert(dataParam, typeof(JObject)),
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
    /// runtime binder-path delegate built by <see cref="BuildSource"/>, which resolves
    /// <paramref name="rawValue"/> as a path expression each time the step executes and coerces the
    /// result via <see cref="ToTimeSpan"/>. <paramref name="propertyName"/> is the primitive's
    /// TimeSpan property (<c>Period</c> for <see cref="WorkflowCore.Primitives.Delay"/>,
    /// <c>Interval</c> for <see cref="WorkflowCore.Primitives.Recur"/>).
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

        // Target: a member-access lambda onto TStepBody's propertyName property, built via
        // reflection since propertyName is only known as a string (mirrors AddConstantObjectInput's
        // target construction, which faces the identical "type known only at runtime" constraint).
        var property = typeof(TStepBody).GetProperty(propertyName)
            ?? throw new InvalidOperationException(
                $"Step type '{typeof(TStepBody).FullName}' has no public '{propertyName}' property to bind " +
                "the loader's interval Input onto.");

        var stepParam = Expression.Parameter(typeof(TStepBody), "s");
        var target = Expression.Lambda(Expression.Property(stepParam, property), stepParam);

        step.Inputs.Add(new MemberMapParameter(source, target));
    }

    // Tries .NET TimeSpan format first, then ISO-8601 duration (XmlConvert). Keeps the existing
    // TimeSpan literals working; adds "PT2H"/"PT30M"/"P1DT2H" support the spec's deadlines use.
    // `raw` is nullable because the runtime call site's token can be a non-string JToken whose
    // string coercion is null-flowing; XmlConvert.ToTimeSpan(null) throws ArgumentNullException
    // (not FormatException), so null must be rejected explicitly before either parse attempt.
    private static bool TryParseInterval(string? raw, out TimeSpan span)
    {
        if (raw is null) { span = default; return false; }
        if (TimeSpan.TryParse(raw, out span)) return true;
        try { span = System.Xml.XmlConvert.ToTimeSpan(raw); return true; }
        catch (FormatException) { span = default; return false; }
    }
}
