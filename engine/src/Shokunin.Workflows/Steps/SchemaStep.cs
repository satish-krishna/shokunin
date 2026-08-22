using System;
using Newtonsoft.Json.Linq;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Paths;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Steps;

/// <summary>
/// Base class for a workflow step that binds a slice of pure-JSON workflow data
/// (<c>ctx.Workflow.Data</c>, a <see cref="JObject"/> -- see ADR-0003, "JObject-as-Data contract";
/// the data model must be JObject directly, never a POCO envelope) to a typed
/// <typeparamref name="TInput"/>, runs typed user logic in <see cref="Execute"/>, and writes the
/// typed <typeparamref name="TOutput"/> result back into the same JObject -- either merged at root
/// or at a declared JSONPath location (see <see cref="OutputPath"/>). If <see cref="OutcomeFrom"/>
/// is set, evaluates it against the post-output data and produces a native
/// <see cref="ExecutionResult.Outcome(object)"/> for the loader's branching (ADR-0007) to route on.
/// </summary>
/// <remarks>
/// <para>
/// <b><see cref="Binder"/> is INJECTED, not constructor-resolved -- there is no
/// <see cref="IBinderRegistry"/> dependency anywhere in this class.</b>
/// <see cref="Loading.ShokuninDefinitionLoader"/> resolves the workflow's <c>inputLanguage</c>
/// against the registry ONCE, at <c>Load()</c> time (the "unknown language fails fast at load"
/// guarantee), and wires the resulting stateless <see cref="IPathBinder"/> instance onto every
/// step's <see cref="Binder"/> property via the same constant-expression <c>Inputs</c> mechanism
/// used for <see cref="InputPath"/>/<see cref="OutputPath"/> -- decompiling
/// <c>WorkflowCore.Models.WorkflowStep.ConstructBody(IServiceProvider)</c> and
/// <c>WorkflowCore.Services.WorkflowExecutor.ExecuteStep</c> (WorkflowCore.dll 3.14.0, ilspycmd)
/// confirms <c>IStepParameter.AssignInput</c> runs AFTER <c>ConstructBody</c> and BEFORE
/// <c>RunAsync</c> -- exactly the seam this class needs, since the loader never holds the step body
/// instance itself. A step constructed directly (bypassing the loader) must set
/// <see cref="Binder"/> itself before <see cref="RunAsync"/> runs -- <see cref="ResolveReadBinder"/>
/// throws a clear diagnostic otherwise.
/// </para>
/// </remarks>
public abstract class SchemaStep<TInput, TOutput> : StepBodyAsync
{
    /// <summary>
    /// Constructs the step. No dependencies -- see this class's remarks for why
    /// <see cref="Binder"/> is injected rather than constructor-resolved.
    /// </summary>
    protected SchemaStep()
    {
    }

    /// <summary>
    /// The resolved binder for this step's READ expressions (<see cref="InputPath"/>,
    /// <see cref="OutcomeFrom"/>) -- e.g. a <c>JsonPathBinder</c> or <c>JmesPathBinder</c>, resolved
    /// from the workflow's declared <c>inputLanguage</c>. Injected by
    /// <see cref="Loading.ShokuninDefinitionLoader"/> at load time as a constant Input (see this
    /// class's remarks); a directly hand-constructed step must set this itself. Does NOT govern
    /// <see cref="OutputPath"/> -- writing is a location operation, not a query, so
    /// <see cref="OutputPath"/> is always JSONPath regardless of this property.
    /// </summary>
    public IPathBinder? Binder { get; set; }

    /// <summary>
    /// Read expression, evaluated by <see cref="Binder"/>, selecting <typeparamref name="TInput"/>
    /// from the workflow data. Null/empty selects the whole document.
    /// </summary>
    public string? InputPath { get; set; }

    /// <summary>
    /// JSONPath write destination for the <typeparamref name="TOutput"/> result -- ALWAYS JSONPath,
    /// never governed by <see cref="Binder"/> (see this class's remarks). Null/empty merges
    /// the output at the document root (<c>JObject.Merge</c>, array-replace). When set, must be a
    /// simple dotted location path (e.g. <c>"$.score"</c>, <c>"$.order.decision"</c>) -- a JSONPath
    /// with filters/wildcards is not a valid write target and throws a diagnostic.
    /// </summary>
    public string? OutputPath { get; set; }

    /// <summary>
    /// Read expression, evaluated by <see cref="Binder"/> over the POST-output workflow data, whose
    /// selected value becomes a native <see cref="ExecutionResult.Outcome(object)"/> for the
    /// loader's branching (ADR-0007) to route on. Null/empty means this step is not a branch
    /// point -- <see cref="RunAsync"/> returns <see cref="ExecutionResult.Next()"/> instead.
    /// </summary>
    public string? OutcomeFrom { get; set; }

    /// <summary>
    /// When true, <see cref="ReadInput"/> binds <typeparamref name="TInput"/> from the current
    /// foreach item (<c>ctx.Item</c>, which must be a JObject) instead of the whole workflow document.
    /// The loader sets this on foreach body steps; default false preserves all existing behavior.
    /// </summary>
    public bool BindsFromItem { get; set; }

    /// <summary>
    /// Where this step's output is written. Default <see cref="SchemaStepOutputMode.Document"/> is the
    /// existing behavior. The loader sets <see cref="SchemaStepOutputMode.Discarded"/> on foreach body
    /// steps (side-effect-only). See <see cref="SchemaStepOutputMode"/>.
    /// </summary>
    public SchemaStepOutputMode OutputMode { get; set; } = SchemaStepOutputMode.Document;

    /// <summary>
    /// Typed step logic. <paramref name="input"/> is bound from the workflow data via
    /// <see cref="InputPath"/>, evaluated by <see cref="Binder"/>; the returned <typeparamref
    /// name="TOutput"/> is written back via <see cref="OutputPath"/>.
    /// </summary>
    protected abstract Task<TOutput> Execute(TInput input, IStepExecutionContext ctx);

    private IPathBinder ResolveReadBinder() =>
        Binder ?? throw new InvalidOperationException(
            "SchemaStep.Binder was not set -- the loader injects the read binder resolved from " +
            "the workflow's inputLanguage; a directly-constructed step must set Binder.");

    /// <summary>
    /// Selects <see cref="InputPath"/> (evaluated by <see cref="Binder"/>) from <paramref name="data"/>
    /// and deserializes it to <typeparamref name="TInput"/>. Throws a diagnostic naming the path
    /// when it matches nothing.
    /// </summary>
    protected virtual TInput ReadInput(JObject data)
    {
        var token = ResolveReadBinder().Select(data, InputPath);
        if (token is null)
        {
            throw new InvalidOperationException(
                $"InputPath '{InputPath ?? "(null)"}' did not match any data in the workflow " +
                "object.");
        }

        return token.ToObject<TInput>()!;
    }

    /// <summary>
    /// Writes <paramref name="output"/> into <paramref name="data"/>: merged at root when
    /// <see cref="OutputPath"/> is null/empty, or set at that JSONPath location otherwise. Gated on
    /// <see cref="OutputMode"/> -- see that enum's remarks.
    /// </summary>
    protected virtual void WriteOutput(JObject data, TOutput output)
    {
        switch (OutputMode)
        {
            case SchemaStepOutputMode.Discarded:
                return;
            case SchemaStepOutputMode.Collected:
                throw new NotSupportedException(
                    "SchemaStepOutputMode.Collected (per-item foreach write-back) is reserved for a " +
                    "future version and is not implemented; the loader never sets it in v1.");
        }

        if (string.IsNullOrEmpty(OutputPath))
        {
            data.Merge(JObject.FromObject(output!), new JsonMergeSettings
            {
                MergeArrayHandling = MergeArrayHandling.Replace,
            });
            return;
        }

        LocationWriter.WriteAtPath(data, OutputPath, JToken.FromObject(output!));
    }


    /// <summary>
    /// Resolves the current foreach item (<c>ctx.Item</c>) as the read root for a body step with
    /// <see cref="BindsFromItem"/> set. v1 foreach requires an array of objects for typed body
    /// binding (the scalar-item constraint) -- anything else throws a clear diagnostic.
    /// </summary>
    private static JObject ResolveItemRoot(IStepExecutionContext ctx)
    {
        if (ctx.Item is JObject itemObject)
        {
            return itemObject;
        }

        throw new InvalidOperationException(
            "A foreach body step binds from the current item, but the item was " +
            $"'{ctx.Item?.GetType().FullName ?? "null"}', not a JObject. v1 foreach requires an array " +
            "of objects for typed body binding (the scalar-item constraint).");
    }

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        if (ctx.Workflow.Data is not JObject data)
        {
            throw new InvalidOperationException(
                "SchemaStep requires ctx.Workflow.Data to be a JObject directly (ADR-0003: the " +
                "JObject-as-Data contract -- workflow data must be IWorkflow<JObject>, never a POCO " +
                $"wrapping a JObject), but the runtime type was " +
                $"'{ctx.Workflow.Data?.GetType().FullName ?? "null"}'.");
        }

        var readRoot = BindsFromItem ? ResolveItemRoot(ctx) : data;
        var input = ReadInput(readRoot);
        var output = await Execute(input, ctx);
        WriteOutput(data, output);

        if (!string.IsNullOrEmpty(OutcomeFrom))
        {
            var value = ResolveReadBinder().Select(data, OutcomeFrom);
            return ExecutionResult.Outcome(NormalizeOutcomeValue(value)!);
        }

        return ExecutionResult.Next();
    }

    /// <summary>
    /// Normalizes a resolved <see cref="OutcomeFrom"/> token to the value the loader's
    /// <c>outcomes</c>-key matching (<c>object.Equals</c> against the JSON-object-key strings the
    /// loader wires as <see cref="WorkflowCore.Models.ValueOutcome.Value"/> constants -- see
    /// <see cref="Loading.SchemaStepBuilder.BuildBranchOutcomes"/>) can actually match against.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A JSON <b>string</b> passes through unquoted, unchanged from the prior
    /// <c>value.ToObject&lt;object&gt;()</c> behavior -- routing on a string <c>outcomeFrom</c>
    /// result is untouched by this method.
    /// </para>
    /// <para>
    /// A non-string JSON scalar (bool/number) is stringified to its JSON-consistent text via
    /// <c>JToken.ToString(Newtonsoft.Json.Formatting.None)</c> -- <b>not</b> a naive C#
    /// <c>.ToString()</c>. Empirically, <c>JValue(true).ToString()</c> yields the CLR-cased
    /// <c>"True"</c>, while <c>JValue(true).ToString(Formatting.None)</c> yields the JSON-cased
    /// <c>"true"</c> that a JSON <c>outcomes: { "true": ... }</c> key can actually match; a JMESPath
    /// <c>length(...)</c> result (<see cref="Newtonsoft.Json.Linq.JTokenType.Integer"/>) formats as
    /// <c>"3"</c>, with no quotes and no trailing <c>.0</c>. Before this normalization, nothing
    /// could route on a non-string outcome value at all: a raw boxed <see langword="bool"/>/
    /// <see langword="long"/>/<see langword="double"/> never <c>object.Equals</c>s a JSON string
    /// key, so it always fell through to <c>default</c> (or the runtime unmatched-outcome guard) --
    /// this change is purely additive, enabling routing that previously could never match.
    /// </para>
    /// <para>
    /// <see langword="null"/> -- either a real C# <see langword="null"/> (no match; both binders'
    /// no-match contract) or a present <see cref="Newtonsoft.Json.Linq.JTokenType.Null"/> token
    /// (JSONPath's "present but explicitly null") -- normalizes to a real C#
    /// <see langword="null"/> <see cref="WorkflowCore.Models.ExecutionResult.OutcomeValue"/>,
    /// matching the prior <c>value?.ToObject&lt;object&gt;()</c> behavior for both cases.
    /// </para>
    /// <para>
    /// Array/object tokens are not an expected routing key shape; they stringify to their JSON text
    /// (e.g. <c>[1,2,3]</c>) rather than throwing -- no <c>outcomes</c> key is expected to match
    /// one, so this is a "does not crash" allowance, not a supported routing path.
    /// </para>
    /// </remarks>
    private static object? NormalizeOutcomeValue(JToken? value)
    {
        if (value is null || value.Type == Newtonsoft.Json.Linq.JTokenType.Null)
        {
            return null;
        }

        if (value.Type == Newtonsoft.Json.Linq.JTokenType.String)
        {
            return value.Value<string>();
        }

        return value.ToString(Newtonsoft.Json.Formatting.None);
    }
}
