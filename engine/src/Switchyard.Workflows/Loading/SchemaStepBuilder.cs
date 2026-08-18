using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Schemas;
using Switchyard.Workflows.Steps;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// The shared leaf/branch <see cref="WorkflowStep"/>-building core, used by BOTH top-level
/// non-foreach steps AND foreach body steps (inside <c>SwitchyardDefinitionLoader.BuildForeachStep</c>)
/// -- moved out of <see cref="SwitchyardDefinitionLoader"/> as its own shared infrastructure, not a
/// per-shape strategy.
/// </summary>
internal static class SchemaStepBuilder
{
    /// <summary>
    /// Builds one <see cref="WorkflowStep"/> from a runtime step body <see cref="Type"/>
    /// (<c>typeof(WorkflowStep&lt;&gt;).MakeGenericType(stepBodyType)</c> -- generalizing the
    /// compile-time-known <c>WorkflowStep&lt;TStepBody&gt;</c> construction to a resolved runtime
    /// Type; the generic constructor sets <c>BodyType</c>), wires its constant-expression Inputs,
    /// and its routing outcomes -- EITHER the null-matching linear-routing outcome if it
    /// declares a <c>next</c> (leaf shape) OR the value-matching <c>outcomes</c>/<c>default</c>
    /// outcomes if it declares <see cref="StepDefinition.Outcomes"/> (branch shape) -- never
    /// both, per <see cref="SwitchyardDefinitionLoader"/>'s remarks on branching.
    /// </summary>
    internal static WorkflowStep BuildStep(
        Type stepBodyType,
        int intId,
        StepDefinition stepDefinition,
        IPathBinder resolvedBinder,
        IReadOnlyDictionary<string, int> idsByStringId,
        string workflowId,
        int workflowVersion,
        IStepErrorPolicyStore stepErrorPolicyStore,
        IStepSchemaProvider schemaProvider,
        IServiceProviderIsService serviceProviderIsService,
        List<PendingUnmatchedOutcomeGuard> pendingGuards)
    {
        // Checked before anything else is built -- see ValidateStepConstructible's own remarks for
        // the runtime silent-stall footgun this closes.
        StepValidation.ValidateStepConstructible(serviceProviderIsService, stepBodyType, stepDefinition, workflowId);
        // Schema-independent, checked before anything else is built.
        ValidateRoutingShape(stepDefinition, workflowId);
        // outputPath syntax, moved from first-execution to load time.
        StepValidation.ValidateOutputPathSyntax(stepDefinition, workflowId);

        var workflowStepType = typeof(WorkflowStep<>).MakeGenericType(stepBodyType);
        var step = (WorkflowStep)Activator.CreateInstance(workflowStepType)!;

        step.Id = intId;
        step.Name = stepDefinition.Id;
        step.ExternalId = stepDefinition.Id;

        // Property names are hardened to nameof() against SchemaStep<object, object> -- the loader
        // only knows the RESOLVED step Type at runtime (it could be any SchemaStep<TIn, TOut> closure),
        // but InputPath/OutputPath/Binder/OutcomeFrom are declared non-generically on the
        // SchemaStep<,> base itself, so nameof() against any closed generic instantiation of it
        // resolves to the same property name and now breaks at COMPILE time if SchemaStep is renamed.
        StepInputs.AddConstantInput(step, stepBodyType, nameof(SchemaStep<object, object>.InputPath), stepDefinition.InputPath);
        StepInputs.AddConstantInput(step, stepBodyType, nameof(SchemaStep<object, object>.OutputPath), stepDefinition.OutputPath);
        StepInputs.AddConstantObjectInput(step, stepBodyType, nameof(SchemaStep<object, object>.Binder), resolvedBinder);

        if (stepDefinition.OnError is not null)
        {
            OnErrorApplier.ApplyOnError(step, intId, stepDefinition, idsByStringId, workflowId, workflowVersion, stepErrorPolicyStore);
        }

        if (stepDefinition.Outcomes is { Count: > 0 })
        {
            BuildBranchOutcomes(step, stepBodyType, stepDefinition, idsByStringId, workflowId, schemaProvider, pendingGuards);
        }
        else if (!string.IsNullOrEmpty(stepDefinition.Next))
        {
            if (!idsByStringId.TryGetValue(stepDefinition.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares next " +
                    $"'{stepDefinition.Next}', which does not match any step id in this workflow.");
            }

            step.Outcomes.Add(new ValueOutcome
            {
                // ExecutionResult.Next() sets OutcomeValue = null; a hand-built definition
                // only advances through a matching Outcome, so the match-value lambda must also
                // return null (ignoring `data`) rather than some non-null constant. This shape is
                // LEAF-ONLY -- see this class's remarks for why it must never
                // coexist with the value-matching outcomes BuildBranchOutcomes adds.
                Value = (Expression<Func<object, object>>)(_ => null!),
                NextStep = nextIntId,
                ExternalNextStepId = stepDefinition.Next,
            });
        }

        return step;
    }

    /// <summary>
    /// Wires the branch shape onto <paramref name="step"/>: <see cref="StepDefinition.OutcomeFrom"/>
    /// as a constant Input (so the DI-constructed <c>SchemaStep</c> emits
    /// <c>ExecutionResult.Outcome(&lt;selected value&gt;)</c> -- the same mechanism), one value-matching
    /// <see cref="ValueOutcome"/> per <see cref="StepDefinition.Outcomes"/> entry, and -- if
    /// <see cref="StepDefinition.Default"/> is set -- a native NOT-any-explicit-key
    /// <c>ExpressionOutcome&lt;object&gt;</c> fallback. See <see cref="SwitchyardDefinitionLoader"/>'s
    /// remarks for the decompiled evidence behind why the fallback is expressed this way rather than
    /// reshaping <c>SchemaStep</c>. Adds NO null-matching outcome -- this method
    /// and the leaf `next` branch in <see cref="BuildStep"/> are mutually exclusive by construction
    /// (leaf and branch step shapes stay disjoint).
    /// <para>
    /// Validates enum-exhaustiveness (<see cref="ValidateEnumExhaustiveness"/>)
    /// BEFORE wiring anything, and -- when <see cref="StepDefinition.Default"/> is absent -- registers
    /// a <see cref="PendingUnmatchedOutcomeGuard"/> instead of leaving the step with no catch-all at
    /// all (the runtime fail-fast net; see <see cref="SwitchyardDefinitionLoader.AppendUnmatchedOutcomeGuards"/>).
    /// </para>
    /// </summary>
    internal static void BuildBranchOutcomes(
        WorkflowStep step,
        Type stepBodyType,
        StepDefinition stepDefinition,
        IReadOnlyDictionary<string, int> idsByStringId,
        string workflowId,
        IStepSchemaProvider schemaProvider,
        List<PendingUnmatchedOutcomeGuard> pendingGuards)
    {
        // Enum-exhaustiveness validated BEFORE any mutation of `step`, so a
        // rejection here leaves nothing half-wired.
        ValidateEnumExhaustiveness(schemaProvider, stepBodyType, stepDefinition, workflowId);

        StepInputs.AddConstantInput(step, stepBodyType, nameof(SchemaStep<object, object>.OutcomeFrom), stepDefinition.OutcomeFrom);

        // EqualityComparer<object>.Default dispatches to each element's own Equals override at
        // runtime -- for the strings JSON outcome keys deserialize to, that is ordinal value equality,
        // matching ValueOutcome.Matches' own object.Equals(...) comparison exactly.
        var explicitValues = new HashSet<object>();

        foreach (var (matchValue, targetStepId) in stepDefinition.Outcomes!)
        {
            if (!idsByStringId.TryGetValue(targetStepId, out var targetIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outcome " +
                    $"'{matchValue}' -> '{targetStepId}', which does not match any step id in this " +
                    "workflow.");
            }

            explicitValues.Add(matchValue);

            // Reflection-built equivalent of `(Expression<Func<object, object>>)(_ => matchValue)` --
            // ProgrammaticBranchingTests' proven "constant match-value delegate" shape, built
            // via Expression APIs since matchValue is only known at load time, not compile time.
            var dataParameter = Expression.Parameter(typeof(object), "data");
            var valueLambda = Expression.Lambda(Expression.Constant(matchValue, typeof(object)), dataParameter);

            step.Outcomes.Add(new ValueOutcome
            {
                Value = valueLambda,
                NextStep = targetIntId,
                ExternalNextStepId = targetStepId,
                Label = matchValue,
            });
        }

        if (string.IsNullOrEmpty(stepDefinition.Default))
        {
            // No `default` -- rather than leaving this step with only value-matching
            // outcomes (an unmatched OutcomeValue would then build NO next pointer at all, the
            // silent-stall landmine this closes), register a pending runtime fail-fast
            // guard. AppendUnmatchedOutcomeGuards (called once, after every JSON step has been built)
            // appends the actual synthetic step and wires the catch-all ExpressionOutcome onto `step`.
            pendingGuards.Add(new PendingUnmatchedOutcomeGuard(
                step, explicitValues, stepDefinition.Id, stepDefinition.OutcomeFrom!));
            return;
        }

        if (!idsByStringId.TryGetValue(stepDefinition.Default, out var defaultIntId))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares default " +
                $"'{stepDefinition.Default}', which does not match any step id in this workflow.");
        }

        // Native fallback (see this class's remarks): an ExpressionOutcome<object>
        // whose predicate is TRUE exactly when the emitted OutcomeValue is NOT one of this step's
        // explicit outcomes keys. Cannot double-fire alongside a matched ValueOutcome above, unlike a
        // null-matching ValueOutcome (which ValueOutcome.Matches' decompiled equality quirk would make
        // match every value, matched or not).
        Expression<Func<object, object, bool>> defaultPredicate =
            (data, outcomeValue) => !explicitValues.Contains(outcomeValue);

        step.Outcomes.Add(new ExpressionOutcome<object>(defaultPredicate)
        {
            NextStep = defaultIntId,
            ExternalNextStepId = stepDefinition.Default,
            Label = "default",
        });
    }

    /// <summary>
    /// Enum-exhaustiveness -- the headline feature. Calls
    /// <see cref="IStepSchemaProvider.GetSchema"/> for <paramref name="stepBodyType"/>, then
    /// <see cref="StepSchema.IsRoutingEnumStringSerialized"/> with the step's RAW <c>outputPath</c>
    /// and <c>outcomeFrom</c> (this relativizes internally -- see that method's own remarks for why
    /// passing a hand-stripped path here would be wrong).
    /// </summary>
    /// <remarks>
    /// Three-way branch on the result:
    /// <list type="bullet">
    /// <item><description>
    /// <b>null</b> -- <c>outcomeFrom</c> does not resolve to an enum field in this step's OWN output
    /// (non-enum routing, or it reads a field entirely outside this step's output region). SKIPS
    /// exhaustiveness here -- it genuinely cannot be enumerated from this step's schema alone; the
    /// runtime fail-fast guard is the net for this case.
    /// </description></item>
    /// <item><description>
    /// <b>false</b> -- the routing enum is NOT string-serialized (numeric at runtime, per
    /// <c>StepSchema</c>'s remarks on THE CONSISTENCY RULE). REJECTS at load: a numeric-serialized
    /// routing enum can never equal the JSON string <c>outcomes</c> keys workflow-core's
    /// <c>ValueOutcome.Matches</c> compares against, so every branch would silently fall through
    /// (to <c>default</c> if present, else the runtime guard) on EVERY execution -- a load-time reject
    /// closes this trap before a single instance ever runs into it.
    /// </description></item>
    /// <item><description>
    /// <b>true</b> -- string-serialized enum. Does full exhaustiveness via
    /// <see cref="StepSchema.EnumValuesForOutcome"/>: every <c>outcomes</c> key must be one of the
    /// enum's string values (REJECTS an unknown key, naming it and the allowed set), and every enum
    /// value must be handled by an <c>outcomes</c> key OR a present <c>default</c> (REJECTS a
    /// non-exhaustive branch with no <c>default</c>, naming the unhandled value(s) -- the
    /// "switch-style exhaustiveness without routing in code" payoff this delivers).
    /// </description></item>
    /// </list>
    /// </remarks>
    internal static void ValidateEnumExhaustiveness(
        IStepSchemaProvider schemaProvider, Type stepBodyType, StepDefinition stepDefinition, string workflowId)
    {
        var schema = schemaProvider.GetSchema(stepBodyType);
        var outcomeFrom = stepDefinition.OutcomeFrom!; // ValidateRoutingShape already guarantees non-empty.

        var isStringEnum = schema.IsRoutingEnumStringSerialized(stepDefinition.OutputPath, outcomeFrom);
        if (isStringEnum is null)
        {
            return;
        }

        if (isStringEnum == false)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': routing enum on step '{stepDefinition.Id}' (outcomeFrom " +
                $"'{outcomeFrom}') must be string-serialized via StringEnumConverter to match string " +
                "outcomes keys.");
        }

        var enumValues = schema.EnumValuesForOutcome(stepDefinition.OutputPath, outcomeFrom)!;
        var enumValueSet = new HashSet<string>(enumValues, StringComparer.Ordinal);

        var unknownKeys = stepDefinition.Outcomes!.Keys.Where(key => !enumValueSet.Contains(key)).ToList();
        if (unknownKeys.Count > 0)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outcomes key(s) " +
                $"'{string.Join("', '", unknownKeys)}', which are not valid values of the routing " +
                $"enum resolved from outcomeFrom '{outcomeFrom}' (allowed: " +
                $"'{string.Join("', '", enumValues)}').");
        }

        if (!string.IsNullOrEmpty(stepDefinition.Default))
        {
            // A default fallback covers every value not explicitly keyed -- exhaustiveness is not
            // required (default is a legitimate catch-all, not just a v1 stopgap).
            return;
        }

        var unhandled = enumValues.Where(value => !stepDefinition.Outcomes!.ContainsKey(value)).ToList();
        if (unhandled.Count > 0)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' does not handle routing enum " +
                $"value(s) '{string.Join("', '", unhandled)}' via 'outcomes' and declares no " +
                "'default'. Add an 'outcomes' entry for each remaining value, or a 'default' " +
                "fallback, to make this branch exhaustive.");
        }
    }

    /// <summary>
    /// Structural, schema-independent. Rejects two ambiguous/nonsensical routing
    /// shapes before anything is built: a step declaring BOTH <see cref="StepDefinition.Outcomes"/>
    /// and <see cref="StepDefinition.Next"/> (which routing shape wins is undefined -- and per
    /// <see cref="SwitchyardDefinitionLoader"/>'s remarks a stray null-matching <c>next</c>-outcome would
    /// match every branch, every time, not just the linear case), and a step declaring
    /// <see cref="StepDefinition.Outcomes"/> WITHOUT <see cref="StepDefinition.OutcomeFrom"/> (nothing
    /// to route on -- and per the confirmed hazard, a missing <c>outcomeFrom</c> alongside a present
    /// <c>default</c> would otherwise silently route to <c>default</c> on EVERY execution, never
    /// actually branching).
    /// </summary>
    internal static void ValidateRoutingShape(StepDefinition stepDefinition, string workflowId)
    {
        var hasOutcomes = stepDefinition.Outcomes is { Count: > 0 };
        var hasNext = !string.IsNullOrEmpty(stepDefinition.Next);

        if (hasOutcomes && hasNext)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares both 'outcomes' and " +
                "'next' -- a step must be either a linear leaf ('next') or a branch point " +
                "('outcomes'), never both (ambiguous routing).");
        }

        if (hasOutcomes && string.IsNullOrEmpty(stepDefinition.OutcomeFrom))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares 'outcomes' without " +
                "'outcomeFrom' -- there is nothing to route on, and a missing 'outcomeFrom' would " +
                "otherwise silently route to 'default' (when present) on every execution rather " +
                "than actually branching.");
        }
    }
}
