using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Steps;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// Parses the v1 JSON workflow-definition format (spec §4: leaf routing (Task 6) and branching
/// (Task 7)) into a registrable <see cref="WorkflowDefinition"/>, entirely via public workflow-core
/// model types. This
/// is the custom loader that REPLACES <c>WorkflowCore.DSL</c>: NO <c>WorkflowCore.DSL</c>, NO
/// <c>System.Linq.Dynamic.Core</c>, NO dynamic-LINQ, NO quoted-string Inputs anywhere in this class
/// (ADR-0004). <c>inputPath</c>/<c>outputPath</c>/<c>inputLanguage</c> are carried onto each freshly
/// DI-constructed <c>SchemaStep</c> body as PLAIN CONSTANT string values via workflow-core's own
/// setter-delegate <c>Inputs</c> mechanism (<see cref="MemberMapParameter"/>) -- the exact mechanism
/// the fluent <c>.Input(step => step.Prop, data => value)</c> builder uses internally (decompiled
/// from <c>WorkflowCore.Services.StepBuilder&lt;TData,TStepBody&gt;.Input</c>, WorkflowCore.dll
/// 3.14.0, ilspycmd -- see the Task 6 report for the full decompiled shape).
/// </summary>
/// <remarks>
/// <para>
/// This class honors four traps that each silently break routing or execution if missed (see the
/// Task 6 report for the full decompiled evidence behind each):
/// </para>
/// <list type="number">
/// <item><description>
/// <b>Constant-expression Inputs, never dynamic-LINQ.</b> Each non-null <c>inputPath</c>/
/// <c>outputPath</c>/<c>inputLanguage</c> value becomes a <see cref="MemberMapParameter"/> whose
/// source lambda is <c>Expression.Constant(theParsedString)</c> (ignoring its <c>data</c> parameter)
/// and whose target lambda is a runtime-built member-access expression onto the resolved step Type's
/// property. Workflow-core applies these via <c>IStepParameter.AssignInput</c> AFTER
/// <c>WorkflowStep.ConstructBody</c> (DI construction) and BEFORE <c>RunAsync</c> (confirmed by
/// decompiling <c>WorkflowCore.Services.WorkflowExecutor.ExecuteStep</c>) -- exactly the seam
/// <c>Switchyard.Workflows.Steps.SchemaStep</c> (Task 5) needs, since the loader never holds the step
/// body instance itself.
/// </description></item>
/// <item><description>
/// <b>String step id -&gt; integer <c>NextStep</c>.</b> The JSON uses string step ids, but
/// workflow-core's runtime routing (<c>ExecutionPointerFactory.BuildNextPointer</c>) reads ONLY the
/// integer <c>IStepOutcome.NextStep</c> -- <c>ExternalNextStepId</c> (string) is never dereferenced
/// by the executor (ADR-0007, Task 2 decompile). Every step gets a sequential integer <c>Id</c>
/// (definition order), and every <c>next</c> target is resolved through a <c>stringId -&gt; intId</c>
/// map built up front.
/// </description></item>
/// <item><description>
/// <b>Entry step <c>Id == 0</c>.</b> <c>ExecutionPointerFactory.BuildGenesisPointer</c> hardcodes the
/// workflow's starting pointer to <c>StepId = 0</c>. The FIRST step in the JSON's <c>steps</c> array
/// (definition order) is the entry point, and is assigned integer <c>Id = 0</c> simply by being index
/// 0 in the sequential assignment above -- no special-casing needed.
/// </description></item>
/// <item><description>
/// <b>Null-matching <see cref="ValueOutcome"/> for a linear <c>next</c>.</b> A hand-built
/// <see cref="WorkflowStep"/> does not advance via <c>Children</c>; <c>ExecutionResult.Next()</c> sets
/// <c>OutcomeValue = null</c>, and <c>ExecutionResultProcessor.ProcessExecutionResult</c> routes a
/// hand-built definition ONLY through matching <c>Outcomes</c> (Task 5's decompile finding). Every
/// step with a <c>next</c> therefore gets a <see cref="ValueOutcome"/> whose value lambda always
/// returns <c>null</c> and whose <c>NextStep</c> is the resolved integer id of <c>next</c>; a step
/// with no <c>next</c> gets no outcomes at all (ends the workflow). This mirrors
/// <c>SchemaStepTests.BuildLinearDefinition</c> (Task 5) exactly, generalized from a compile-time
/// <c>Type[]</c> to a runtime-resolved step <see cref="Type"/> per JSON step.
/// </description></item>
/// <item><description>
/// <b>Branching (Task 7): <c>outcomes</c>/<c>outcomeFrom</c>/<c>default</c>, native, no engine-side
/// resolver.</b> Decompiling <c>WorkflowCore.Models.ValueOutcome.Matches</c> (WorkflowCore.dll 3.14.0,
/// ilspycmd) shows it is NOT pure equality:
/// <code>
/// public bool Matches(ExecutionResult executionResult, object data)
/// {
///     if (!object.Equals(GetValue(data), executionResult.OutcomeValue))
///         return GetValue(data) == null;
///     return true;
/// }
/// </code>
/// A null-returning <c>Value</c> lambda (trap 4's linear-<c>next</c> shape) therefore matches ANY
/// <c>OutcomeValue</c>, not just null -- this is precisely why a branching step must never carry one
/// alongside value-matching outcomes (a stray null-matcher would fire on every branch, every time,
/// not just on a typo'd path). <c>ExecutionResultProcessor.ProcessExecutionResult</c> also confirms
/// via <c>step.Outcomes.Where(x =&gt; x.Matches(result, workflow.Data))</c> that it builds a pointer for
/// EVERY matching outcome (not first-match), so any accidental double-match becomes a real double
/// pointer, not just a benign redundant check.
/// <para>
/// For each JSON <c>outcomes</c> entry, this loader builds a <see cref="ValueOutcome"/> whose
/// (reflection-built) <c>Value</c> lambda ignores <c>data</c> and returns the JSON key as a constant --
/// the same "constant match-value delegate" shape <c>ProgrammaticBranchingTests</c> (Task 2) proved,
/// just built via <see cref="Expression"/> APIs since the match value is only known at load time.
/// </para>
/// <para>
/// <c>default</c> is expressed NATIVELY (option A of the Task 7 brief's discovery point) via
/// <c>WorkflowCore.Models.ExpressionOutcome&lt;TData&gt;</c> -- a second public <c>IStepOutcome</c>
/// implementation (also decompiled) whose constructor takes an
/// <c>Expression&lt;Func&lt;TData, object, bool&gt;&gt;</c> PREDICATE and whose <c>Matches</c> invokes it
/// as <c>_func((TData)data, executionResult.OutcomeValue)</c> -- i.e., unlike <see cref="ValueOutcome"/>,
/// it receives the actual emitted <c>OutcomeValue</c> and can express an arbitrary boolean condition
/// over it, not just constant equality. This loader's <c>default</c> outcome is an
/// <c>ExpressionOutcome&lt;object&gt;</c> whose predicate is
/// <c>(data, outcomeValue) =&gt; !explicitValues.Contains(outcomeValue)</c> -- it matches an emitted value
/// if and only if that value is NOT one of the step's explicit <c>outcomes</c> keys, so it can never
/// double-fire alongside a matched <see cref="ValueOutcome"/>. No SchemaStep change and no
/// Switchyard-layer resolver were needed; both outcome kinds are unmodified public workflow-core model
/// types sitting side by side in the same <c>step.Outcomes</c> list.
/// </para>
/// </description></item>
/// </list>
/// </remarks>
public class SwitchyardDefinitionLoader
{
    private readonly IStepTypeRegistry _stepTypes;
    private readonly IStepErrorPolicyStore _stepErrorPolicyStore;

    /// <summary>
    /// <paramref name="stepErrorPolicyStore"/> is REQUIRED, not optional -- Task 8 Part 2's
    /// engine-enforced <c>maxRetries</c> cap (ADR-0008) has no native Workflow-Core home to live in
    /// (<see cref="WorkflowStep"/> has no <c>MaxRetries</c>/<c>OnExhausted</c> property), so
    /// <see cref="Load"/> writes any step's <c>onError.maxRetries</c> policy here as it parses. A
    /// nullable/optional store would let a workflow declare <c>maxRetries</c> and have it silently
    /// ignored with no store to write it into -- exactly the "silent no-op" this constructor refuses
    /// to allow. See <see cref="Switchyard.Workflows.ErrorHandling.StepErrorPolicyEnforcer"/> for the
    /// runtime reader (a host-attached <c>IWorkflowHost.OnStepError</c> subscriber -- this loader
    /// never touches an <c>IWorkflowHost</c> itself, per ADR-0001).
    /// </summary>
    public SwitchyardDefinitionLoader(IStepTypeRegistry stepTypes, IStepErrorPolicyStore stepErrorPolicyStore)
    {
        _stepTypes = stepTypes ?? throw new ArgumentNullException(nameof(stepTypes));
        _stepErrorPolicyStore = stepErrorPolicyStore ?? throw new ArgumentNullException(nameof(stepErrorPolicyStore));
    }

    /// <summary>
    /// Parses <paramref name="json"/> (spec §4 v1 envelope; leaf and branching steps) and builds a
    /// registrable <see cref="WorkflowDefinition"/>: <see cref="WorkflowDefinition.Id"/>/
    /// <see cref="WorkflowDefinition.Version"/> from the envelope's <c>id</c>/<c>version</c>, one
    /// <see cref="WorkflowStep"/> per JSON step (built via <c>typeof(WorkflowStep&lt;&gt;).MakeGenericType</c>
    /// against the type <see cref="IStepTypeRegistry.Resolve"/> returns for its <c>stepType</c>).
    /// Does not register the definition -- callers pass the result to
    /// <c>IWorkflowRegistry.RegisterWorkflow</c>.
    /// </summary>
    public WorkflowDefinition Load(string json)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);

        var parsed = JsonConvert.DeserializeObject<SwitchyardDefinition>(json)
            ?? throw new InvalidOperationException("The workflow definition JSON deserialized to null.");

        if (parsed.Steps.Count == 0)
        {
            throw new InvalidOperationException($"Workflow '{parsed.Id}' declares no steps.");
        }

        // Trap 2/3: string step id -> sequential integer id (definition order). The first step
        // (index 0) is the entry point and therefore already gets Id == 0 -- no special-casing.
        var idsByStringId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < parsed.Steps.Count; i++)
        {
            var stringId = parsed.Steps[i].Id;
            if (string.IsNullOrEmpty(stringId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{parsed.Id}': step at index {i} has no 'id'.");
            }

            if (!idsByStringId.TryAdd(stringId, i))
            {
                throw new InvalidOperationException(
                    $"Workflow '{parsed.Id}': duplicate step id '{stringId}'.");
            }
        }

        var definition = new WorkflowDefinition
        {
            Id = parsed.Id,
            Version = parsed.Version,
            DataType = typeof(JObject),
        };

        for (var i = 0; i < parsed.Steps.Count; i++)
        {
            var stepDefinition = parsed.Steps[i];
            var stepBodyType = _stepTypes.Resolve(stepDefinition.StepType);

            var step = BuildStep(
                stepBodyType, i, stepDefinition, parsed.InputLanguage, idsByStringId, parsed.Id, parsed.Version,
                _stepErrorPolicyStore);
            definition.Steps.Add(step);
        }

        return definition;
    }

    /// <summary>
    /// Builds one <see cref="WorkflowStep"/> from a runtime step body <see cref="Type"/>
    /// (<c>typeof(WorkflowStep&lt;&gt;).MakeGenericType(stepBodyType)</c> -- generalizing Task 2/5's
    /// compile-time-known <c>WorkflowStep&lt;TStepBody&gt;</c> construction to a resolved runtime
    /// Type; the generic constructor sets <c>BodyType</c>), wires its constant-expression Inputs
    /// (trap 1), and its routing outcomes -- EITHER the null-matching linear-routing outcome if it
    /// declares a <c>next</c> (trap 4, leaf shape) OR the value-matching <c>outcomes</c>/<c>default</c>
    /// outcomes if it declares <see cref="StepDefinition.Outcomes"/> (Task 7, branch shape) -- never
    /// both, per this class's remarks on the branching trap.
    /// </summary>
    private static WorkflowStep BuildStep(
        Type stepBodyType,
        int intId,
        StepDefinition stepDefinition,
        string? workflowInputLanguage,
        IReadOnlyDictionary<string, int> idsByStringId,
        string workflowId,
        int workflowVersion,
        IStepErrorPolicyStore stepErrorPolicyStore)
    {
        var workflowStepType = typeof(WorkflowStep<>).MakeGenericType(stepBodyType);
        var step = (WorkflowStep)Activator.CreateInstance(workflowStepType)!;

        step.Id = intId;
        step.Name = stepDefinition.Id;
        step.ExternalId = stepDefinition.Id;

        // Property names are hardened to nameof() against SchemaStep<object, object> -- the loader
        // only knows the RESOLVED step Type at runtime (it could be any SchemaStep<TIn, TOut> closure),
        // but InputPath/OutputPath/InputLanguage/OutcomeFrom are declared non-generically on the
        // SchemaStep<,> base itself, so nameof() against any closed generic instantiation of it
        // resolves to the same property name and now breaks at COMPILE time if SchemaStep is renamed.
        AddConstantInput(step, stepBodyType, nameof(SchemaStep<object, object>.InputPath), stepDefinition.InputPath);
        AddConstantInput(step, stepBodyType, nameof(SchemaStep<object, object>.OutputPath), stepDefinition.OutputPath);
        AddConstantInput(step, stepBodyType, nameof(SchemaStep<object, object>.InputLanguage), workflowInputLanguage);

        if (stepDefinition.OnError is not null)
        {
            ApplyOnError(step, intId, stepDefinition, idsByStringId, workflowId, workflowVersion, stepErrorPolicyStore);
        }

        if (stepDefinition.Outcomes is { Count: > 0 })
        {
            BuildBranchOutcomes(step, stepBodyType, stepDefinition, idsByStringId, workflowId);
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
                // Trap 4: ExecutionResult.Next() sets OutcomeValue = null; a hand-built definition
                // only advances through a matching Outcome, so the match-value lambda must also
                // return null (ignoring `data`) rather than some non-null constant. This shape is
                // LEAF-ONLY -- see the branching trap in this class's remarks for why it must never
                // coexist with the value-matching outcomes BuildBranchOutcomes adds.
                Value = (Expression<Func<object, object>>)(_ => null!),
                NextStep = nextIntId,
                ExternalNextStepId = stepDefinition.Next,
            });
        }

        return step;
    }

    /// <summary>
    /// Task 8 Part 1 -- the straightforward native <c>onError</c> mapping (spec §4.2): <c>behavior</c>
    /// -&gt; <see cref="WorkflowStep.ErrorBehavior"/> (parsed against the decompiled
    /// <see cref="WorkflowErrorHandling"/> enum -- <c>Retry</c>/<c>Suspend</c>/<c>Terminate</c>/
    /// <c>Compensate</c>), <c>retryInterval</c> -&gt; <see cref="WorkflowStep.RetryInterval"/>, and
    /// <c>compensateWith</c> -&gt; <see cref="WorkflowStep.CompensationStepId"/> (resolved from the
    /// JSON's string stepId to its int id via the same <paramref name="idsByStringId"/> map trap-2
    /// uses for <c>next</c>/<c>outcomes</c> targets -- decompiling <c>WorkflowStep.CompensationStepId</c>
    /// (<c>WorkflowCore.Models.WorkflowStep</c>, WorkflowCore.dll 3.14.0, ilspycmd) confirms it is a
    /// plain <c>int?</c>, exactly like <c>IStepOutcome.NextStep</c>).
    /// <para>
    /// Task 8 Part 2 -- the engine-enforced <c>maxRetries</c> cap (ADR-0008, gate cleared): when
    /// <paramref name="stepDefinition"/> declares <c>behavior: retry</c> AND a <c>maxRetries</c>, this
    /// also writes a <see cref="StepErrorPolicy"/> into <paramref name="stepErrorPolicyStore"/> keyed
    /// by <c>(workflowId, workflowVersion, intId)</c> -- native <see cref="WorkflowStep"/> has no
    /// <c>MaxRetries</c>/<c>OnExhausted</c> property to carry this on (decompile-confirmed: its only
    /// error-related members are <c>ErrorBehavior</c>/<c>RetryInterval</c>/<c>CompensationStepId</c>),
    /// so the cap lives in this app-registered store instead, read back at runtime by
    /// <see cref="Switchyard.Workflows.ErrorHandling.StepErrorPolicyEnforcer"/> from a host-attached
    /// <c>IWorkflowHost.OnStepError</c> subscription (this loader itself still never touches a host,
    /// per ADR-0001). <c>onExhausted</c> defaults to <see cref="WorkflowErrorHandling.Suspend"/> per
    /// spec §4.2 and is fail-fast validated against <c>suspend</c>/<c>terminate</c>/<c>compensate</c>
    /// (never <c>retry</c> -- that would be a cap escalating back into the very thing it caps).
    /// <c>onExhausted: compensate</c> reuses <c>compensateWith</c> (v1 has only one compensation
    /// target per step) and fails fast if it's absent.
    /// </para>
    /// </summary>
    private static void ApplyOnError(
        WorkflowStep step,
        int intId,
        StepDefinition stepDefinition,
        IReadOnlyDictionary<string, int> idsByStringId,
        string workflowId,
        int workflowVersion,
        IStepErrorPolicyStore stepErrorPolicyStore)
    {
        var onError = stepDefinition.OnError!;

        if (!Enum.TryParse<WorkflowErrorHandling>(onError.Behavior, ignoreCase: true, out var behavior))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares onError.behavior " +
                $"'{onError.Behavior}', which is not one of retry/suspend/compensate/terminate.");
        }

        step.ErrorBehavior = behavior;
        step.RetryInterval = onError.RetryInterval;

        int? compensateIntId = null;
        if (!string.IsNullOrEmpty(onError.CompensateWith))
        {
            if (!idsByStringId.TryGetValue(onError.CompensateWith, out var resolvedCompensateIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares onError.compensateWith " +
                    $"'{onError.CompensateWith}', which does not match any step id in this workflow.");
            }

            compensateIntId = resolvedCompensateIntId;
            step.CompensationStepId = compensateIntId;
        }

        if (behavior != WorkflowErrorHandling.Retry || !onError.MaxRetries.HasValue)
        {
            return;
        }

        var onExhausted = ParseOnExhausted(onError.OnExhausted, stepDefinition, workflowId);

        int? exhaustedCompensationStepId = null;
        if (onExhausted == WorkflowErrorHandling.Compensate)
        {
            if (compensateIntId is null)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares onError.onExhausted " +
                    "'compensate' but no onError.compensateWith target to compensate with.");
            }

            exhaustedCompensationStepId = compensateIntId;
        }

        stepErrorPolicyStore.Set(
            workflowId, workflowVersion, intId,
            new StepErrorPolicy(onError.MaxRetries.Value, onExhausted, exhaustedCompensationStepId));
    }

    /// <summary>
    /// Resolves <c>onError.onExhausted</c> (spec §4.2) -- null/empty defaults to
    /// <see cref="WorkflowErrorHandling.Suspend"/>; otherwise fail-fast parses it, rejecting
    /// <see cref="WorkflowErrorHandling.Retry"/> (not one of the spec's three valid onExhausted
    /// values) as clearly as an unrecognized string.
    /// </summary>
    private static WorkflowErrorHandling ParseOnExhausted(
        string? rawOnExhausted, StepDefinition stepDefinition, string workflowId)
    {
        if (string.IsNullOrEmpty(rawOnExhausted))
        {
            return WorkflowErrorHandling.Suspend;
        }

        if (!Enum.TryParse<WorkflowErrorHandling>(rawOnExhausted, ignoreCase: true, out var onExhausted)
            || onExhausted == WorkflowErrorHandling.Retry)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares onError.onExhausted " +
                $"'{rawOnExhausted}', which is not one of suspend/terminate/compensate.");
        }

        return onExhausted;
    }

    /// <summary>
    /// Wires the Task 7 branch shape onto <paramref name="step"/>: <see cref="StepDefinition.OutcomeFrom"/>
    /// as a constant Input (so the DI-constructed <c>SchemaStep</c> emits
    /// <c>ExecutionResult.Outcome(&lt;selected value&gt;)</c> -- Task 5's mechanism), one value-matching
    /// <see cref="ValueOutcome"/> per <see cref="StepDefinition.Outcomes"/> entry, and -- if
    /// <see cref="StepDefinition.Default"/> is set -- a native NOT-any-explicit-key
    /// <c>ExpressionOutcome&lt;object&gt;</c> fallback. See this class's remarks for the decompiled
    /// evidence behind why the fallback is expressed this way (option A: native, no engine-side
    /// resolver) rather than reshaping <c>SchemaStep</c>. Adds NO null-matching outcome -- this method
    /// and the leaf `next` branch in <see cref="BuildStep"/> are mutually exclusive by construction
    /// (hard constraint 1: leaf and branch step shapes stay disjoint).
    /// </summary>
    private static void BuildBranchOutcomes(
        WorkflowStep step,
        Type stepBodyType,
        StepDefinition stepDefinition,
        IReadOnlyDictionary<string, int> idsByStringId,
        string workflowId)
    {
        AddConstantInput(step, stepBodyType, nameof(SchemaStep<object, object>.OutcomeFrom), stepDefinition.OutcomeFrom);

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
            // ProgrammaticBranchingTests' (Task 2) proven "constant match-value delegate" shape, built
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
            return;
        }

        if (!idsByStringId.TryGetValue(stepDefinition.Default, out var defaultIntId))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares default " +
                $"'{stepDefinition.Default}', which does not match any step id in this workflow.");
        }

        // Native fallback (decompile option A -- see this class's remarks): an ExpressionOutcome<object>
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
    /// Adds a <see cref="MemberMapParameter"/> to <paramref name="step"/>'s <c>Inputs</c> that
    /// assigns the plain constant string <paramref name="value"/> onto <paramref name="stepBodyType"/>'s
    /// <paramref name="propertyName"/> property -- trap 1's constant-expression mechanism. No-op when
    /// <paramref name="value"/> is null/empty (the freshly DI-constructed step body's property
    /// already defaults to null, so there's nothing to carry).
    /// </summary>
    private static void AddConstantInput(WorkflowStep step, Type stepBodyType, string propertyName, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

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
        // resulting boxed string to the target property's declared type (string) at invoke time.
        var dataParameter = Expression.Parameter(typeof(object), "data");
        var source = Expression.Lambda(Expression.Constant(value, typeof(object)), dataParameter);

        step.Inputs.Add(new MemberMapParameter(source, target));
    }
}
