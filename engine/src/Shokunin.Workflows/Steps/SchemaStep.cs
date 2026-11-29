using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Json;
using Shokunin.Workflows.Paths;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Steps;

/// <summary>
/// Base class for a workflow step that binds a slice of pure-JSON workflow data
/// (<c>ctx.Workflow.Data</c>, a <see cref="JsonObject"/> -- see ADR-0003; the data model must be
/// <see cref="JsonObject"/> directly, never a POCO envelope) to a typed <typeparamref name="TInput"/>,
/// runs typed user logic in <see cref="Execute"/>, and writes the typed <typeparamref name="TOutput"/>
/// result back into the same <see cref="JsonObject"/> -- either merged at root or at a declared
/// JSONPath location (see <see cref="OutputPath"/>). If <see cref="OutcomeFrom"/> is set, evaluates
/// it against the post-output data and produces a native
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
/// used for <see cref="InputPath"/>/<see cref="OutputPath"/>. A step constructed directly
/// (bypassing the loader) must set <see cref="Binder"/> itself before <see cref="RunAsync"/> runs
/// -- <see cref="ResolveReadBinder"/> throws a clear diagnostic otherwise.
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
    /// the output at the document root (<see cref="JsonNodeMerge.MergeReplaceArrays"/>). When set,
    /// must be a simple dotted location path (e.g. <c>"$.score"</c>, <c>"$.order.decision"</c>) --
    /// a JSONPath with filters/wildcards is not a valid write target and throws a diagnostic.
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
    /// foreach item (<c>ctx.Item</c>, which must be a <see cref="JsonObject"/>) instead of the whole
    /// workflow document. The loader sets this on foreach body steps; default false preserves all
    /// existing behavior.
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
    /// and deserializes it to <typeparamref name="TInput"/> using <see cref="ShokuninJsonOptions.Default"/>.
    /// Throws a diagnostic naming the path when it matches nothing.
    /// </summary>
    protected virtual TInput ReadInput(JsonObject data)
    {
        var selection = ResolveReadBinder().Select(data, InputPath);
        if (!selection.Found)
        {
            throw new InvalidOperationException(
                $"InputPath '{InputPath ?? "(null)"}' did not match any data in the workflow " +
                "object.");
        }

        if (selection.Value is null)
        {
            return default!;
        }

        return selection.Value.Deserialize<TInput>(ShokuninJsonOptions.Default)!;
    }

    /// <summary>
    /// Writes <paramref name="output"/> into <paramref name="data"/> using
    /// <see cref="ShokuninJsonOptions.Default"/>: merged at root when <see cref="OutputPath"/> is
    /// null/empty, or set at that JSONPath location otherwise. Gated on <see cref="OutputMode"/>.
    /// </summary>
    protected virtual void WriteOutput(JsonObject data, TOutput output)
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

        var serialized = JsonSerializer.SerializeToNode(output, ShokuninJsonOptions.Default);

        if (string.IsNullOrEmpty(OutputPath))
        {
            if (serialized is JsonObject obj)
            {
                JsonNodeMerge.MergeReplaceArrays(data, obj);
            }
            return;
        }

        LocationWriter.WriteAtPath(data, OutputPath, serialized);
    }

    /// <summary>
    /// Resolves the current foreach item (<c>ctx.Item</c>) as the read root for a body step with
    /// <see cref="BindsFromItem"/> set. v1 foreach requires an array of objects for typed body
    /// binding (the scalar-item constraint) -- anything else throws a clear diagnostic.
    /// </summary>
    private static JsonObject ResolveItemRoot(IStepExecutionContext ctx)
    {
        if (ctx.Item is JsonObject itemObject)
        {
            return itemObject;
        }

        throw new InvalidOperationException(
            "A foreach body step binds from the current item, but the item was " +
            $"'{ctx.Item?.GetType().FullName ?? "null"}', not a JsonObject. v1 foreach requires an array " +
            "of objects for typed body binding (the scalar-item constraint).");
    }

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        if (ctx.Workflow.Data is not JsonObject data)
        {
            throw new InvalidOperationException(
                "SchemaStep requires ctx.Workflow.Data to be a JsonObject directly (ADR-0003: workflow " +
                "data must be IWorkflow<JsonObject>, never a POCO wrapping a JsonObject), but the runtime " +
                $"type was '{ctx.Workflow.Data?.GetType().FullName ?? "null"}'.");
        }

        var readRoot = BindsFromItem ? ResolveItemRoot(ctx) : data;
        var input = ReadInput(readRoot);
        var output = await Execute(input, ctx);
        WriteOutput(data, output);

        if (!string.IsNullOrEmpty(OutcomeFrom))
        {
            var selection = ResolveReadBinder().Select(data, OutcomeFrom);
            return ExecutionResult.Outcome(NormalizeOutcomeValue(selection)!);
        }

        return ExecutionResult.Next();
    }

    /// <summary>
    /// Normalizes a resolved <see cref="OutcomeFrom"/> selection to the value the loader's
    /// <c>outcomes</c>-key matching (<c>object.Equals</c> against the JSON-object-key strings the
    /// loader wires as <see cref="WorkflowCore.Models.ValueOutcome.Value"/> constants) can match.
    /// Strings pass through unquoted; non-string scalars stringify to JSON text (e.g. <c>"true"</c>,
    /// <c>"3"</c>); missing or JSON <c>null</c> normalizes to C# <see langword="null"/>.
    /// </summary>
    private static object? NormalizeOutcomeValue(PathSelection selection)
    {
        if (!selection.Found || selection.Value is null)
        {
            return null;
        }

        if (selection.Value is JsonValue val && val.GetValueKind() == JsonValueKind.String)
        {
            return val.GetValue<string>();
        }

        return selection.Value.ToJsonString();
    }
}
