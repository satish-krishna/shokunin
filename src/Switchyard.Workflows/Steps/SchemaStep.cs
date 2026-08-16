using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.Paths;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Steps;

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
/// <see cref="Loading.SwitchyardDefinitionLoader"/> resolves the workflow's <c>inputLanguage</c>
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
    /// <see cref="Loading.SwitchyardDefinitionLoader"/> at load time as a constant Input (see this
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

        WriteAtPath(data, OutputPath, JToken.FromObject(output!));
    }

    /// <summary>
    /// Sets <paramref name="value"/> at the simple JSONPath location <paramref name="path"/> inside
    /// <paramref name="root"/>, creating missing intermediate <see cref="JObject"/> nodes along the
    /// way. Newtonsoft has no native set-by-JSONPath API, so this walks the path's dotted segments
    /// by hand -- sufficient for v1's location paths (no filters/wildcards/array indexers, which are
    /// query constructs, not valid write targets).
    /// </summary>
    private static void WriteAtPath(JObject root, string path, JToken value)
    {
        var segments = ParseSimpleLocationPath(path);

        var current = root;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            var segment = segments[i];
            if (current[segment] is not JObject next)
            {
                next = new JObject();
                current[segment] = next;
            }

            current = next;
        }

        current[segments[^1]] = value;
    }

    /// <summary>
    /// Parses a simple dotted JSONPath location (e.g. <c>"$.order.decision"</c>) into its property
    /// segments. Throws a clear diagnostic for anything that is not a simple location -- filters,
    /// wildcards, array indexers, or the bare root <c>"$"</c> (use a null/empty
    /// <see cref="OutputPath"/> to merge at root instead). Grammar shared with
    /// <see cref="Schemas.StepSchema"/> and <see cref="Loading.SwitchyardDefinitionLoader"/> via
    /// <see cref="SimpleLocationPathGrammar"/> -- this
    /// method keeps its own OutputPath-specific wording (see that type's remarks).
    /// </summary>
    private static List<string> ParseSimpleLocationPath(string path)
    {
        if (!SimpleLocationPathGrammar.TryParse(path, out var segments, out var failureReason))
        {
            throw failureReason switch
            {
                SimpleLocationPathGrammar.FailureReason.MissingDollarPrefix => new InvalidOperationException(
                    $"OutputPath '{path}' is not a valid JSONPath location: it must start with '$'."),
                SimpleLocationPathGrammar.FailureReason.BareRoot => new InvalidOperationException(
                    $"OutputPath '{path}' selects the whole document. Use a null/empty OutputPath " +
                    "instead of '$' to merge the output at root."),
                SimpleLocationPathGrammar.FailureReason.InvalidCharacters => new InvalidOperationException(
                    $"OutputPath '{path}' is not a simple JSONPath location -- filters, wildcards, and " +
                    "array indexers are query constructs and are not valid write targets. Use a simple " +
                    "dotted path such as '$.order.decision'."),
                SimpleLocationPathGrammar.FailureReason.MissingDotAfterDollar => new InvalidOperationException(
                    $"OutputPath '{path}' is not a valid JSONPath location: expected '.' after '$'."),
                _ => new InvalidOperationException($"OutputPath '{path}' does not name any property."),
            };
        }

        return new List<string>(segments);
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
            return ExecutionResult.Outcome(value?.ToObject<object>()!);
        }

        return ExecutionResult.Next();
    }
}
