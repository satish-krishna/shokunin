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
/// <b>The <see cref="IBinderRegistry"/> is constructor-injected -- there is no static default
/// anywhere in this class.</b> Register it as a singleton in the app's <c>ServiceCollection</c>
/// (<c>services.AddSingleton&lt;IBinderRegistry&gt;(appRegistry)</c>) alongside the concrete
/// <see cref="SchemaStep{TInput, TOutput}"/> subclass itself (e.g.
/// <c>services.AddTransient&lt;MyStep&gt;()</c>). This is not an assumption: decompiling
/// <c>WorkflowCore.Models.WorkflowStep.ConstructBody(IServiceProvider)</c> (WorkflowCore.dll
/// 3.14.0, ilspycmd) shows it calls <c>serviceProvider.GetService(BodyType)</c> first, falling back
/// to a public parameterless-constructor invocation only if that returns null. Registering the
/// concrete step type in the same <c>ServiceCollection</c> that <c>AddWorkflow(...)</c> builds
/// means <c>GetService(BodyType)</c> resolves it through the standard
/// <c>Microsoft.Extensions.DependencyInjection</c> container -- which performs ordinary
/// constructor injection, including this <see cref="IBinderRegistry"/> parameter -- with no
/// service-locator call anywhere in this class. <c>WorkflowCore.Services.WorkflowExecutor</c>
/// resolves step bodies from a fresh <c>IServiceScope</c> per step execution
/// (<c>_serviceProvider.CreateScope()</c> -> <c>step.ConstructBody(scope.ServiceProvider)</c>), so a
/// singleton-registered <see cref="IBinderRegistry"/> is handed to every execution of every
/// registered step type. Proven end-to-end (Mongo-persisted, DI-registered concrete step types) by
/// <c>SchemaStepTests.Typed_output_flows_as_json_to_next_step_typed_input_via_DI_injected_registry</c>.
/// </para>
/// </remarks>
public abstract class SchemaStep<TInput, TOutput> : StepBodyAsync
{
    private readonly IBinderRegistry _registry;

    /// <summary>
    /// Constructs the step with its <see cref="IBinderRegistry"/> dependency. Concrete subclasses
    /// declare their own public constructor accepting <see cref="IBinderRegistry"/> and forward it
    /// here -- workflow-core resolves that constructor's parameters via DI (see this class's
    /// remarks); there is no parameterless constructor and no static default registry.
    /// </summary>
    protected SchemaStep(IBinderRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    /// <summary>
    /// The binding language this workflow declares for READ expressions (<see cref="InputPath"/>,
    /// <see cref="OutcomeFrom"/>) -- e.g. "jsonpath", "jmespath". Null/empty resolves to the
    /// registry's default (JSONPath). Resolved into an <see cref="IPathBinder"/> via the
    /// constructor-injected registry on every read. Does NOT govern <see cref="OutputPath"/> --
    /// writing is a location operation, not a query, so <see cref="OutputPath"/> is always JSONPath
    /// regardless of this property.
    /// </summary>
    public string? InputLanguage { get; set; }

    /// <summary>
    /// Read expression (in <see cref="InputLanguage"/>) selecting <typeparamref name="TInput"/> from
    /// the workflow data. Null/empty selects the whole document.
    /// </summary>
    public string? InputPath { get; set; }

    /// <summary>
    /// JSONPath write destination for the <typeparamref name="TOutput"/> result -- ALWAYS JSONPath,
    /// never governed by <see cref="InputLanguage"/> (see this class's remarks). Null/empty merges
    /// the output at the document root (<c>JObject.Merge</c>, array-replace). When set, must be a
    /// simple dotted location path (e.g. <c>"$.score"</c>, <c>"$.order.decision"</c>) -- a JSONPath
    /// with filters/wildcards is not a valid write target and throws a diagnostic.
    /// </summary>
    public string? OutputPath { get; set; }

    /// <summary>
    /// Read expression (in <see cref="InputLanguage"/>), evaluated over the POST-output workflow
    /// data, whose selected value becomes a native <see cref="ExecutionResult.Outcome(object)"/> for
    /// the loader's branching (ADR-0007) to route on. Null/empty means this step is not a branch
    /// point -- <see cref="RunAsync"/> returns <see cref="ExecutionResult.Next()"/> instead.
    /// </summary>
    public string? OutcomeFrom { get; set; }

    /// <summary>
    /// Typed step logic. <paramref name="input"/> is bound from the workflow data via
    /// <see cref="InputPath"/>/<see cref="InputLanguage"/>; the returned <typeparamref
    /// name="TOutput"/> is written back via <see cref="OutputPath"/>.
    /// </summary>
    protected abstract Task<TOutput> Execute(TInput input, IStepExecutionContext ctx);

    private IPathBinder ResolveReadBinder() => _registry.Resolve(InputLanguage);

    /// <summary>
    /// Selects <see cref="InputPath"/> (in <see cref="InputLanguage"/>) from <paramref name="data"/>
    /// and deserializes it to <typeparamref name="TInput"/>. Throws a diagnostic naming the path
    /// when it matches nothing.
    /// </summary>
    protected virtual TInput ReadInput(JObject data)
    {
        var token = ResolveReadBinder().Select(data, InputPath);
        if (token is null)
        {
            throw new InvalidOperationException(
                $"InputPath '{InputPath ?? "(null)"}' (language " +
                $"'{InputLanguage ?? BinderRegistry.DefaultLanguage}') did not match any data in the " +
                "workflow object.");
        }

        return token.ToObject<TInput>()!;
    }

    /// <summary>
    /// Writes <paramref name="output"/> into <paramref name="data"/>: merged at root when
    /// <see cref="OutputPath"/> is null/empty, or set at that JSONPath location otherwise.
    /// </summary>
    protected virtual void WriteOutput(JObject data, TOutput output)
    {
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
    /// <see cref="SimpleLocationPathGrammar"/> (extracted per the final pre-merge review, M-3) -- this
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

        var input = ReadInput(data);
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
