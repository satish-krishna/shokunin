using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// Parses the v1 JSON workflow-definition format (spec §4, leaf steps only -- Task 6 scope) into a
/// registrable <see cref="WorkflowDefinition"/>, entirely via public workflow-core model types. This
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
/// </list>
/// </remarks>
public class SwitchyardDefinitionLoader
{
    private readonly IStepTypeRegistry _stepTypes;

    public SwitchyardDefinitionLoader(IStepTypeRegistry stepTypes)
    {
        _stepTypes = stepTypes ?? throw new ArgumentNullException(nameof(stepTypes));
    }

    /// <summary>
    /// Parses <paramref name="json"/> (spec §4 v1 envelope, leaf steps only) and builds a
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

            var step = BuildStep(stepBodyType, i, stepDefinition, parsed.InputLanguage, idsByStringId, parsed.Id);
            definition.Steps.Add(step);
        }

        return definition;
    }

    /// <summary>
    /// Builds one <see cref="WorkflowStep"/> from a runtime step body <see cref="Type"/>
    /// (<c>typeof(WorkflowStep&lt;&gt;).MakeGenericType(stepBodyType)</c> -- generalizing Task 2/5's
    /// compile-time-known <c>WorkflowStep&lt;TStepBody&gt;</c> construction to a resolved runtime
    /// Type; the generic constructor sets <c>BodyType</c>), wires its constant-expression Inputs
    /// (trap 1), and its null-matching linear-routing outcome if it declares a <c>next</c> (trap 4).
    /// </summary>
    private static WorkflowStep BuildStep(
        Type stepBodyType,
        int intId,
        StepDefinition stepDefinition,
        string? workflowInputLanguage,
        IReadOnlyDictionary<string, int> idsByStringId,
        string workflowId)
    {
        var workflowStepType = typeof(WorkflowStep<>).MakeGenericType(stepBodyType);
        var step = (WorkflowStep)Activator.CreateInstance(workflowStepType)!;

        step.Id = intId;
        step.Name = stepDefinition.Id;
        step.ExternalId = stepDefinition.Id;

        // Property names match Switchyard.Workflows.Steps.SchemaStep<TInput,TOutput>'s public
        // InputPath/OutputPath/InputLanguage properties (Task 5) -- string literals, not nameof,
        // since the loader only knows the resolved step Type at runtime, not the SchemaStep base
        // generic closure.
        AddConstantInput(step, stepBodyType, "InputPath", stepDefinition.InputPath);
        AddConstantInput(step, stepBodyType, "OutputPath", stepDefinition.OutputPath);
        AddConstantInput(step, stepBodyType, "InputLanguage", workflowInputLanguage);

        if (!string.IsNullOrEmpty(stepDefinition.Next))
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
                // return null (ignoring `data`) rather than some non-null constant.
                Value = (Expression<Func<object, object>>)(_ => null!),
                NextStep = nextIntId,
                ExternalNextStepId = stepDefinition.Next,
            });
        }

        return step;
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
