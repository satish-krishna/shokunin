using System;
using System.Linq.Expressions;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Loading;

internal static class StepInputs
{
    /// <summary>
    /// Adds a <see cref="MemberMapParameter"/> to <paramref name="step"/>'s <c>Inputs</c> that
    /// assigns the plain constant string <paramref name="value"/> onto <paramref name="stepBodyType"/>'s
    /// <paramref name="propertyName"/> property -- the constant-expression mechanism. No-op when
    /// <paramref name="value"/> is null/empty (the freshly DI-constructed step body's property
    /// already defaults to null, so there's nothing to carry).
    /// </summary>
    internal static void AddConstantInput(WorkflowStep step, Type stepBodyType, string propertyName, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        AddConstantObjectInput(step, stepBodyType, propertyName, value);
    }

    /// <summary>
    /// Adds a <see cref="MemberMapParameter"/> to <paramref name="step"/>'s <c>Inputs</c> that
    /// assigns the plain constant object <paramref name="value"/> onto <paramref name="stepBodyType"/>'s
    /// <paramref name="propertyName"/> property -- the same constant-expression mechanism
    /// <see cref="AddConstantInput"/> uses for strings, generalized to any reference-typed constant
    /// (e.g. the load-time-resolved <c>IPathBinder</c> carried onto <c>SchemaStep.Binder</c>).
    /// Unlike <see cref="AddConstantInput"/>, <paramref name="value"/> must be non-null -- there is
    /// no null/empty "nothing to carry" case for a resolved binder.
    /// </summary>
    internal static void AddConstantObjectInput(WorkflowStep step, Type stepBodyType, string propertyName, object value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var property = stepBodyType.GetProperty(propertyName)
            ?? throw new InvalidOperationException(
                $"Step type '{stepBodyType.FullName}' has no public '{propertyName}' property to bind " +
                "the loader's constant Input onto.");

        // Target: a member-access lambda onto the resolved step Type -- built via reflection since
        // the step Type is only known at runtime (Expression<Func<TStepBody, TInput>> in the fluent
        // builder's compile-time-known-TStepBody signature; MemberMapParameter's ctor only requires
        // a bare LambdaExpression whose Body is a MemberAccess node, which Expression.Lambda(...)
        // over Expression.Property(...) satisfies identically).
        var stepParameter = Expression.Parameter(stepBodyType, "step");
        var target = Expression.Lambda(Expression.Property(stepParameter, property), stepParameter);

        // Source: a constant-returning lambda over `data` -- ignores its input, never parses a
        // dynamic-LINQ string, never quotes the value. MemberMapParameter.Assign converts the
        // resulting boxed value to the target property's declared type at invoke time.
        var dataParameter = Expression.Parameter(typeof(object), "data");
        var source = Expression.Lambda(Expression.Constant(value, typeof(object)), dataParameter);

        step.Inputs.Add(new MemberMapParameter(source, target));
    }
}
