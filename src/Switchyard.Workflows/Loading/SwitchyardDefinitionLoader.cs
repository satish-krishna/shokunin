using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Paths;
using Switchyard.Workflows.Schemas;
using Switchyard.Workflows.Steps;
using WorkflowCore.Models;
using WorkflowCore.Primitives;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// Parses the v1 JSON workflow-definition format (leaf routing and branching) into a registrable
/// <see cref="WorkflowDefinition"/>, entirely via public workflow-core model types. This
/// is the custom loader that REPLACES <c>WorkflowCore.DSL</c>: NO <c>WorkflowCore.DSL</c>, NO
/// <c>System.Linq.Dynamic.Core</c>, NO dynamic-LINQ, NO quoted-string Inputs anywhere in this class
/// (ADR-0004). <c>inputPath</c>/<c>outputPath</c> are carried onto each freshly DI-constructed
/// <c>SchemaStep</c> body as PLAIN CONSTANT string values via workflow-core's own setter-delegate
/// <c>Inputs</c> mechanism (<see cref="MemberMapParameter"/>) -- the exact mechanism the fluent
/// <c>.Input(step => step.Prop, data => value)</c> builder uses internally (decompiled from
/// <c>WorkflowCore.Services.StepBuilder&lt;TData,TStepBody&gt;.Input</c>, WorkflowCore.dll 3.14.0,
/// ilspycmd). The workflow's <c>inputLanguage</c> is resolved to an <c>IPathBinder</c> ONCE, at load
/// time, and that resolved instance is carried onto each step's <c>Binder</c> property via the same
/// mechanism, generalized to carry a non-string constant object.
/// </summary>
/// <remarks>
/// <para>
/// This class handles several conditions that each silently break routing or execution if missed:
/// </para>
/// <list type="number">
/// <item><description>
/// <b>Constant-expression Inputs, never dynamic-LINQ.</b> Each non-null <c>inputPath</c>/
/// <c>outputPath</c> value becomes a <see cref="MemberMapParameter"/> whose source lambda is
/// <c>Expression.Constant(theParsedString)</c> (ignoring its <c>data</c> parameter) and whose target
/// lambda is a runtime-built member-access expression onto the resolved step Type's property; the
/// workflow's load-time-resolved <c>IPathBinder</c> is carried the same way onto the step's
/// <c>Binder</c> property, just with a non-string constant. Workflow-core applies these via
/// <c>IStepParameter.AssignInput</c> AFTER
/// <c>WorkflowStep.ConstructBody</c> (DI construction) and BEFORE <c>RunAsync</c> (confirmed by
/// decompiling <c>WorkflowCore.Services.WorkflowExecutor.ExecuteStep</c>) -- exactly the seam
/// <c>Switchyard.Workflows.Steps.SchemaStep</c> needs, since the loader never holds the step
/// body instance itself.
/// </description></item>
/// <item><description>
/// <b>String step id -&gt; integer <c>NextStep</c>.</b> The JSON uses string step ids, but
/// workflow-core's runtime routing (<c>ExecutionPointerFactory.BuildNextPointer</c>) reads ONLY the
/// integer <c>IStepOutcome.NextStep</c> -- <c>ExternalNextStepId</c> (string) is never dereferenced
/// by the executor (ADR-0007). Every step gets a sequential integer <c>Id</c>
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
/// hand-built definition ONLY through matching <c>Outcomes</c>. Every
/// step with a <c>next</c> therefore gets a <see cref="ValueOutcome"/> whose value lambda always
/// returns <c>null</c> and whose <c>NextStep</c> is the resolved integer id of <c>next</c>; a step
/// with no <c>next</c> gets no outcomes at all (ends the workflow). This mirrors
/// <c>SchemaStepTests.BuildLinearDefinition</c> exactly, generalized from a compile-time
/// <c>Type[]</c> to a runtime-resolved step <see cref="Type"/> per JSON step.
/// </description></item>
/// <item><description>
/// <b>Branching: <c>outcomes</c>/<c>outcomeFrom</c>/<c>default</c>, native, no engine-side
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
/// A null-returning <c>Value</c> lambda (the linear-<c>next</c> shape) therefore matches ANY
/// <c>OutcomeValue</c>, not just null -- this is precisely why a branching step must never carry one
/// alongside value-matching outcomes (a stray null-matcher would fire on every branch, every time,
/// not just on a typo'd path). <c>ExecutionResultProcessor.ProcessExecutionResult</c> also confirms
/// via <c>step.Outcomes.Where(x =&gt; x.Matches(result, workflow.Data))</c> that it builds a pointer for
/// EVERY matching outcome (not first-match), so any accidental double-match becomes a real double
/// pointer, not just a benign redundant check.
/// <para>
/// For each JSON <c>outcomes</c> entry, this loader builds a <see cref="ValueOutcome"/> whose
/// (reflection-built) <c>Value</c> lambda ignores <c>data</c> and returns the JSON key as a constant --
/// the same "constant match-value delegate" shape <c>ProgrammaticBranchingTests</c> proved,
/// just built via <see cref="Expression"/> APIs since the match value is only known at load time.
/// </para>
/// <para>
/// <c>default</c> is expressed NATIVELY via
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
    private readonly IStepSchemaProvider _schemaProvider;
    private readonly IBinderRegistry _binderRegistry;
    private readonly IServiceProviderIsService _serviceProviderIsService;

    /// <summary>
    /// <paramref name="stepErrorPolicyStore"/> is REQUIRED, not optional -- the engine-enforced
    /// <c>maxRetries</c> cap (ADR-0008) has no native Workflow-Core home to live in
    /// (<see cref="WorkflowStep"/> has no <c>MaxRetries</c>/<c>OnExhausted</c> property), so
    /// <see cref="Load"/> writes any step's <c>onError.maxRetries</c> policy here as it parses. A
    /// nullable/optional store would let a workflow declare <c>maxRetries</c> and have it silently
    /// ignored with no store to write it into -- exactly the "silent no-op" this constructor refuses
    /// to allow. See <see cref="Switchyard.Workflows.ErrorHandling.StepErrorPolicyEnforcer"/> for the
    /// runtime reader (a host-attached <c>IWorkflowHost.OnStepError</c> subscriber -- this loader
    /// never touches an <c>IWorkflowHost</c> itself, per ADR-0001).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="schemaProvider"/> is likewise REQUIRED -- <see cref="Load"/> uses it
    /// to enforce enum-exhaustiveness on every branching step, a headline feature of this loader;
    /// a nullable/optional provider would let that validation silently no-op for a
    /// caller that forgot to supply one, exactly the failure mode <paramref name="stepErrorPolicyStore"/>'s
    /// own required-ness above already refuses to allow.
    /// </para>
    /// <para>
    /// <paramref name="binderRegistry"/> is REQUIRED: <see cref="Load"/> resolves the workflow's
    /// <c>inputLanguage</c> against it ONCE, at load time, so an unknown language (e.g. a typo'd
    /// <c>"jsonpatch"</c>) fails fast at
    /// <see cref="Load"/> instead of at the first step's first execution -- where, absent an
    /// <c>onError</c> declaration, native workflow-core's default <see cref="WorkflowErrorHandling"/>
    /// is UNCAPPED <c>Retry</c>, so the resolve failure would otherwise retry forever (the exact
    /// silent-uncapped-retry landmine <see cref="UnmatchedOutcomeGuardStep"/>'s own remarks describe
    /// for a different trigger). The spec requires "unknown -&gt; fail-fast at load"; before this fix
    /// the registry was consulted only at RUNTIME, inside <c>SchemaStep.ResolveReadBinder()</c>, which
    /// structurally could not honor that guarantee. The resolved <c>IPathBinder</c> itself is then
    /// injected into every step's <c>Binder</c> property (see <see cref="BuildStep"/>), so
    /// <c>SchemaStep</c> no longer re-resolves it from a registry on every execution.
    /// </para>
    /// <para>
    /// IMPORTANT: <see cref="Load"/> also writes any step's
    /// <c>onError.maxRetries</c> policy into <paramref name="stepErrorPolicyStore"/>, which
    /// <see cref="Switchyard.Workflows.ErrorHandling.StepErrorPolicyEnforcer"/> reads back at
    /// runtime -- if the store instance passed HERE differs from the one the enforcer resolves via
    /// DI, the cap silently degrades to native-uncapped retry with no error at all. The safe pattern
    /// is to register this loader itself as a DI singleton (<c>services.AddSingleton&lt;SwitchyardDefinitionLoader&gt;()</c>)
    /// and resolve it from the SAME container the enforcer is resolved from, rather than constructing
    /// it by hand with a separately-constructed store -- that way the store instance is shared by
    /// CONSTRUCTION, not by a caller remembering to pass "the same one".
    /// </para>
    /// <para>
    /// <paramref name="serviceProviderIsService"/> is likewise REQUIRED -- <see cref="Load"/> uses it
    /// (in <see cref="ValidateStepConstructible"/>) to close a different silent-stall footgun: step
    /// bodies are built at runtime by workflow-core's <c>WorkflowStep.ConstructBody</c>, which does
    /// <c>serviceProvider.GetService(BodyType) ?? Activator.CreateInstance(BodyType)</c> (parameterless
    /// only). A step type with a constructor dependency that the consumer forgot to register in DI
    /// makes <c>GetService</c> return null and the parameterless <c>Activator</c> fallback throw --
    /// the body never gets built, and the workflow instance silently stalls at
    /// <see cref="WorkflowStatus.Runnable"/> forever, with no error and no page. A nullable/optional
    /// check here would let that footgun silently reappear for any caller who forgot to supply this
    /// dependency -- exactly the failure mode <paramref name="stepErrorPolicyStore"/>'s and
    /// <paramref name="schemaProvider"/>'s own required-ness above already refuse to allow. Microsoft's
    /// own <c>ServiceProvider</c> registers <see cref="IServiceProviderIsService"/> automatically, so a
    /// DI-resolved loader gets this with no extra host registration.
    /// </para>
    /// </remarks>
    public SwitchyardDefinitionLoader(
        IStepTypeRegistry stepTypes, IStepErrorPolicyStore stepErrorPolicyStore, IStepSchemaProvider schemaProvider,
        IBinderRegistry binderRegistry, IServiceProviderIsService serviceProviderIsService)
    {
        _stepTypes = stepTypes ?? throw new ArgumentNullException(nameof(stepTypes));
        _stepErrorPolicyStore = stepErrorPolicyStore ?? throw new ArgumentNullException(nameof(stepErrorPolicyStore));
        _schemaProvider = schemaProvider ?? throw new ArgumentNullException(nameof(schemaProvider));
        _binderRegistry = binderRegistry ?? throw new ArgumentNullException(nameof(binderRegistry));
        _serviceProviderIsService = serviceProviderIsService ?? throw new ArgumentNullException(nameof(serviceProviderIsService));
    }

    /// <summary>
    /// Parses <paramref name="json"/> (v1 envelope; leaf and branching steps) and builds a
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

        // Required.Always only rejects an absent/null "id" -- an empty or
        // whitespace-only string still deserializes successfully and would otherwise reach
        // IWorkflowRegistry.RegisterWorkflow as a nonsensical empty definition id.
        if (string.IsNullOrWhiteSpace(parsed.Id))
        {
            throw new InvalidOperationException("Workflow definition 'id' must not be empty or whitespace.");
        }

        if (parsed.Steps.Count == 0)
        {
            throw new InvalidOperationException($"Workflow '{parsed.Id}' declares no steps.");
        }

        // Resolve the workflow-level inputLanguage ONCE, here, at load
        // time -- the "unknown -> fail-fast at load" guarantee. IBinderRegistry.Resolve
        // already throws InvalidOperationException naming the unknown language and listing the
        // registered ones (null/empty resolves to the default language and does not throw); wrapped
        // here to also name the workflow, matching every other diagnostic this loader throws. The
        // resolved binder itself is captured and injected into every step below (BuildStep) --
        // SchemaStep no longer re-resolves it from a registry on every execution.
        IPathBinder resolvedBinder;
        try
        {
            resolvedBinder = _binderRegistry.Resolve(parsed.InputLanguage);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                $"Workflow '{parsed.Id}' declares inputLanguage '{parsed.InputLanguage}': {ex.Message}", ex);
        }

        // Flatten to id order: each top-level step, and -- immediately after a foreach container --
        // its body steps. This gives every step (top-level and body) a sequential int id in the flat
        // WorkflowDefinition.Steps space, keeps a foreach container's first body at container.Id + 1
        // (workflow-core's own Do convention), and lets body-internal `next` resolve through one map.
        // The first step (index 0 of the flattened list) is the entry point and therefore already
        // gets Id == 0 -- no special-casing.
        var flat = new List<StepDefinition>();
        foreach (var top in parsed.Steps)
        {
            flat.Add(top);
            if (top.Foreach is not null)
            {
                foreach (var body in top.Do ?? new List<StepDefinition>())
                {
                    flat.Add(body);
                }
            }
        }

        var idsByStringId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < flat.Count; i++)
        {
            var stringId = flat[i].Id;
            if (string.IsNullOrEmpty(stringId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{parsed.Id}': a step at flat index {i} has no 'id'.");
            }

            if (!idsByStringId.TryAdd(stringId, i))
            {
                throw new InvalidOperationException(
                    $"Workflow '{parsed.Id}': duplicate step id '{stringId}'.");
            }
        }

        // Every foreach container's own shape is validated as a pre-pass, BEFORE
        // ValidateForeachBodyRouting below -- so a container that is itself malformed (e.g. also
        // declares 'outcomes', which ValidateForeachShape rejects outright as "a container, not a
        // branch point") is reported with that specific diagnostic, not shadowed by the body-routing
        // check noticing that one of its (invalid) outcome targets happens to be a body id.
        // ValidateForeachShape runs again per-container inside BuildForeachStep during the main build
        // loop below -- redundant but harmless (pure validation, no side effects); this pre-pass only
        // exists to establish precedence, not to replace that call.
        foreach (var top in parsed.Steps)
        {
            if (top.Foreach is not null)
            {
                ValidateForeachShape(top, parsed.Id);
            }
        }

        // A foreach body step's routing must stay inside its own loop -- see
        // ValidateForeachBodyRouting's own remarks for why a pointer escaping/entering the Foreach
        // child scope is undefined runtime behavior. Runs once, up front (needs the whole `parsed`
        // step tree, not just one container), before any WorkflowStep is built.
        ValidateForeachBodyRouting(parsed, parsed.Id);

        var definition = new WorkflowDefinition
        {
            Id = parsed.Id,
            Version = parsed.Version,
            DataType = typeof(JObject),
        };

        // Branching steps with no `default` get a synthetic runtime fail-fast guard
        // appended AFTER all JSON-declared steps (see AppendUnmatchedOutcomeGuards) -- collected here
        // as BuildStep/BuildBranchOutcomes walk the JSON so the guard steps' sequential int ids never
        // collide with a JSON-declared step's id.
        var pendingGuards = new List<PendingUnmatchedOutcomeGuard>();

        foreach (var stepDefinition in parsed.Steps)
        {
            if (stepDefinition.Foreach is not null)
            {
                BuildForeachStep(
                    definition, stepDefinition, resolvedBinder, idsByStringId, parsed.Id, parsed.Version,
                    _stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService, pendingGuards);
                continue;
            }

            var stepBodyType = _stepTypes.Resolve(stepDefinition.StepType);
            var step = BuildStep(
                stepBodyType, idsByStringId[stepDefinition.Id], stepDefinition, resolvedBinder, idsByStringId,
                parsed.Id, parsed.Version, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService, pendingGuards);
            definition.Steps.Add(step);
        }

        AppendUnmatchedOutcomeGuards(definition, pendingGuards, parsed.Id);

        return definition;
    }

    /// <summary>
    /// Builds one <see cref="WorkflowStep"/> from a runtime step body <see cref="Type"/>
    /// (<c>typeof(WorkflowStep&lt;&gt;).MakeGenericType(stepBodyType)</c> -- generalizing the
    /// compile-time-known <c>WorkflowStep&lt;TStepBody&gt;</c> construction to a resolved runtime
    /// Type; the generic constructor sets <c>BodyType</c>), wires its constant-expression Inputs,
    /// and its routing outcomes -- EITHER the null-matching linear-routing outcome if it
    /// declares a <c>next</c> (leaf shape) OR the value-matching <c>outcomes</c>/<c>default</c>
    /// outcomes if it declares <see cref="StepDefinition.Outcomes"/> (branch shape) -- never
    /// both, per this class's remarks on branching.
    /// </summary>
    private static WorkflowStep BuildStep(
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
        ValidateStepConstructible(serviceProviderIsService, stepBodyType, stepDefinition, workflowId);
        // Schema-independent, checked before anything else is built.
        ValidateRoutingShape(stepDefinition, workflowId);
        // outputPath syntax, moved from first-execution to load time.
        ValidateOutputPathSyntax(stepDefinition, workflowId);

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
        AddConstantInput(step, stepBodyType, nameof(SchemaStep<object, object>.InputPath), stepDefinition.InputPath);
        AddConstantInput(step, stepBodyType, nameof(SchemaStep<object, object>.OutputPath), stepDefinition.OutputPath);
        AddConstantObjectInput(step, stepBodyType, nameof(SchemaStep<object, object>.Binder), resolvedBinder);

        if (stepDefinition.OnError is not null)
        {
            ApplyOnError(step, intId, stepDefinition, idsByStringId, workflowId, workflowVersion, stepErrorPolicyStore);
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
    /// Builds a <c>foreach</c> container step -- a stock <see cref="WorkflowCore.Primitives.Foreach"/>
    /// <see cref="WorkflowStep{TStepBody}"/> whose <c>Collection</c> is wired via the spike's
    /// <c>Expression.Call(binder.Select)</c> delegate (reading <see cref="StepDefinition.Foreach"/>
    /// from the PARENT document, never item-mode), plus its <see cref="StepDefinition.Do"/> body
    /// steps -- normal <c>SchemaStep</c>-based <see cref="WorkflowStep"/>s built via the existing
    /// <see cref="BuildStep"/>, with <c>BindsFromItem=true</c>/<c>OutputMode=Discarded</c> layered on
    /// top as two more constant Inputs. <c>stepType</c> on the container itself is a marker only
    /// (validated, never resolved to a step class -- see <see cref="ValidateForeachShape"/>).
    /// </summary>
    private static void BuildForeachStep(
        WorkflowDefinition definition,
        StepDefinition stepDefinition,
        IPathBinder resolvedBinder,
        IReadOnlyDictionary<string, int> idsByStringId,
        string workflowId,
        int workflowVersion,
        IStepTypeRegistry stepTypes,
        IStepErrorPolicyStore stepErrorPolicyStore,
        IStepSchemaProvider schemaProvider,
        IServiceProviderIsService serviceProviderIsService,
        List<PendingUnmatchedOutcomeGuard> pendingGuards)
    {
        ValidateForeachShape(stepDefinition, workflowId);

        var containerId = idsByStringId[stepDefinition.Id];
        var container = new WorkflowStep<Foreach>
        {
            Id = containerId,
            Name = stepDefinition.Id,
            ExternalId = stepDefinition.Id,
        };

        // Collection: (object data) => (IEnumerable)binder.Select((JObject)data, "<foreach expr>") ??
        // Array.Empty<object>(). Both IPathBinder implementations (JsonPathBinder, JmesPathBinder)
        // return a real C# null for a no-match path at runtime -- an absent/missing collection is an
        // everyday case, not an error, and stock Foreach.Run's `Collection.Cast<object>()` throws a
        // NullReferenceException on a null Collection. With no `onError` declared that NRE runs under
        // native workflow-core's UNCAPPED retry (ADR-0009): a silent stall, never Complete, never
        // Terminated. Coalescing to an empty IEnumerable makes a missing/empty array iterate zero
        // times instead, matching a leaf's "no items to process" the same way an empty array already
        // does.
        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(resolvedBinder, typeof(IPathBinder)),
            selectMethod,
            Expression.Convert(dataParam, typeof(JObject)),
            Expression.Constant(stepDefinition.Foreach, typeof(string)));
        var collectionOrNull = Expression.Convert(selectCall, typeof(IEnumerable));
        var emptyFallback = Expression.Constant(Array.Empty<object>(), typeof(IEnumerable));
        var collectionSource = Expression.Lambda(Expression.Coalesce(collectionOrNull, emptyFallback), dataParam);
        var collectionTarget = (Expression<Func<Foreach, IEnumerable>>)(x => x.Collection);
        container.Inputs.Add(new MemberMapParameter(collectionSource, collectionTarget));

        AddConstantObjectInput(container, typeof(Foreach), nameof(Foreach.RunParallel), stepDefinition.RunParallel);

        var body = stepDefinition.Do!;
        container.Children.Add(idsByStringId[body[0].Id]);

        // Post-loop continuation (leaf shape): null-matching ValueOutcome -> `next`, if any.
        if (!string.IsNullOrEmpty(stepDefinition.Next))
        {
            if (!idsByStringId.TryGetValue(stepDefinition.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' declares next " +
                    $"'{stepDefinition.Next}', which does not match any step id in this workflow.");
            }

            container.Outcomes.Add(new ValueOutcome
            {
                Value = (Expression<Func<object, object>>)(_ => null!),
                NextStep = nextIntId,
                ExternalNextStepId = stepDefinition.Next,
            });
        }

        definition.Steps.Add(container);

        // Body steps: normal SchemaSteps, item-bound and side-effect-only, chained by their own `next`.
        foreach (var bodyDef in body)
        {
            var bodyType = stepTypes.Resolve(bodyDef.StepType);
            var bodyStep = BuildStep(
                bodyType, idsByStringId[bodyDef.Id], bodyDef, resolvedBinder, idsByStringId,
                workflowId, workflowVersion, stepErrorPolicyStore, schemaProvider, serviceProviderIsService, pendingGuards);

            AddConstantObjectInput(bodyStep, bodyType, nameof(SchemaStep<object, object>.BindsFromItem), true);
            AddConstantObjectInput(bodyStep, bodyType, nameof(SchemaStep<object, object>.OutputMode), SchemaStepOutputMode.Discarded);

            definition.Steps.Add(bodyStep);
        }
    }

    /// <summary>
    /// Structural, schema-independent validation for the <c>foreach</c> shape -- symmetric to
    /// <see cref="ValidateRoutingShape"/>'s leaf/branch checks, but for the container shape: the
    /// literal <c>stepType</c> marker, foreach-is-a-container-not-a-branch-point, non-empty
    /// <c>foreach</c>/<c>do</c>, and leaf-only/side-effect-only body steps (no nested foreach, no
    /// <c>outcomes</c>/<c>outcomeFrom</c>, no <c>outputPath</c>).
    /// </summary>
    private static void ValidateForeachShape(StepDefinition stepDefinition, string workflowId)
    {
        if (!string.Equals(stepDefinition.StepType, "foreach", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' declares stepType " +
                $"'{stepDefinition.StepType}' -- a foreach container's stepType must be the literal " +
                "'foreach' (it is a marker, never resolved to a step class).");
        }

        if (stepDefinition.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(stepDefinition.OutcomeFrom))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares 'foreach' and also " +
                "'outcomes'/'outcomeFrom' -- a foreach is a container, not a branch point.");
        }

        if (string.IsNullOrWhiteSpace(stepDefinition.Foreach))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' has an empty 'foreach' " +
                "expression -- it must name the collection to iterate.");
        }

        if (stepDefinition.Do is not { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' has an empty 'do' body -- " +
                "a foreach must declare at least one body step.");
        }

        foreach (var bodyDef in stepDefinition.Do)
        {
            if (bodyDef.Foreach is not null)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares its own 'foreach' " +
                    "-- nested foreach is not supported in v1 (leaf-only bodies).");
            }

            if (bodyDef.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(bodyDef.OutcomeFrom))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares 'outcomes'/" +
                    "'outcomeFrom' -- v1 loop bodies are leaf-only (no branching inside a loop).");
            }

            if (!string.IsNullOrEmpty(bodyDef.OutputPath))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares 'outputPath' -- v1 " +
                    "loop bodies are side-effect-only and must not write output back into the document. " +
                    "('outputPath' on a body step is reserved for a future per-item write-back feature.)");
            }
        }
    }

    /// <summary>
    /// Fail-fast: a foreach body step's routing must stay INSIDE its own loop. Two directions,
    /// both undefined runtime behavior if left unvalidated (a pointer escaping/entering the
    /// <see cref="Foreach"/> child scope, since a body step lives in <c>Children</c>/the Do-list
    /// convention, not the flat top-level routing graph):
    /// <list type="bullet">
    /// <item><description>
    /// <b>Body -&gt; outside.</b> A body step's <see cref="StepDefinition.Next"/>, if set, must name
    /// another step in the SAME <c>do</c> list. A body step's terminal step legitimately has no
    /// <c>next</c> at all (it just ends the iteration) -- that is valid and not checked here. The same
    /// applies to a body step's <see cref="OnErrorDefinition.CompensateWith"/> (via
    /// <see cref="StepDefinition.OnError"/>) -- a fourth routing vector, structurally identical to
    /// <c>next</c> for this purpose.
    /// </description></item>
    /// <item><description>
    /// <b>Outside -&gt; body.</b> No NON-foreach-body routing target -- any top-level step's
    /// <see cref="StepDefinition.Next"/>, any <see cref="StepDefinition.Outcomes"/> value, any
    /// <see cref="StepDefinition.Default"/>, or any <see cref="OnErrorDefinition.CompensateWith"/> --
    /// may resolve to a body step id, for ANY foreach in the workflow (not just the one the pointing
    /// step happens to be near).
    /// </description></item>
    /// </list>
    /// Runs once, over the whole <paramref name="parsed"/> step tree, before any
    /// <see cref="WorkflowStep"/> is built -- it needs the full picture (every foreach's <c>do</c>
    /// list AND every top-level step's routing) up front, which no single per-container validation
    /// (like <see cref="ValidateForeachShape"/>) has access to on its own. Nested foreach is already
    /// rejected elsewhere (<see cref="ValidateForeachShape"/>), so a body step's own <c>do</c> is
    /// never populated and this only ever walks one level deep.
    /// </summary>
    private static void ValidateForeachBodyRouting(SwitchyardDefinition parsed, string workflowId)
    {
        // id -> the set of sibling ids (including itself) in its own foreach's `do` list.
        var siblingsByBodyId = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        // Every id that is a body step of ANY foreach in this workflow.
        var allBodyIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var top in parsed.Steps)
        {
            if (top.Foreach is null || top.Do is not { Count: > 0 })
            {
                continue;
            }

            var siblingIds = new HashSet<string>(top.Do.Select(b => b.Id), StringComparer.Ordinal);
            foreach (var bodyId in siblingIds)
            {
                allBodyIds.Add(bodyId);
                siblingsByBodyId[bodyId] = siblingIds;
            }
        }

        if (allBodyIds.Count == 0)
        {
            // No foreach in this workflow at all -- nothing to validate.
            return;
        }

        // (a) Body -> outside: each body step's `next`, if set, must stay within its own `do` list.
        foreach (var top in parsed.Steps)
        {
            if (top.Foreach is null || top.Do is not { Count: > 0 })
            {
                continue;
            }

            foreach (var bodyDef in top.Do)
            {
                if (string.IsNullOrEmpty(bodyDef.Next))
                {
                    // No `next` on a body step is valid -- it just ends the iteration.
                    continue;
                }

                if (!siblingsByBodyId[bodyDef.Id].Contains(bodyDef.Next))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares next " +
                        $"'{bodyDef.Next}', which is not another step within the same 'do' list " +
                        $"(foreach '{top.Id}') -- a loop body step may only route to a sibling body " +
                        "step; routing out of the loop body is not supported.");
                }
            }

            // Same direction, fourth routing vector: a body step's onError.compensateWith, if set,
            // must also stay within its own `do` list.
            foreach (var bodyDef in top.Do)
            {
                var compensateWith = bodyDef.OnError?.CompensateWith;
                if (string.IsNullOrEmpty(compensateWith))
                {
                    continue;
                }

                if (!siblingsByBodyId[bodyDef.Id].Contains(compensateWith))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares " +
                        $"onError.compensateWith '{compensateWith}', which is not another step within " +
                        $"the same 'do' list (foreach '{top.Id}') -- a loop body step may only route to " +
                        "a sibling body step; routing out of the loop body is not supported.");
                }
            }
        }

        // (b) Outside -> body: no top-level step's next/outcomes/default may resolve to a body id,
        // for ANY foreach in the workflow.
        foreach (var top in parsed.Steps)
        {
            if (!string.IsNullOrEmpty(top.Next) && allBodyIds.Contains(top.Next))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{top.Id}' declares next '{top.Next}', which is a " +
                    "foreach loop body step -- routing into a loop body from outside it is not " +
                    "supported.");
            }

            if (top.Outcomes is { Count: > 0 })
            {
                foreach (var (matchValue, targetStepId) in top.Outcomes)
                {
                    if (allBodyIds.Contains(targetStepId))
                    {
                        throw new InvalidOperationException(
                            $"Workflow '{workflowId}': step '{top.Id}' declares outcome " +
                            $"'{matchValue}' -> '{targetStepId}', which is a foreach loop body step " +
                            "-- routing into a loop body from outside it is not supported.");
                    }
                }
            }

            if (!string.IsNullOrEmpty(top.Default) && allBodyIds.Contains(top.Default))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{top.Id}' declares default '{top.Default}', " +
                    "which is a foreach loop body step -- routing into a loop body from outside it " +
                    "is not supported.");
            }

            var topCompensateWith = top.OnError?.CompensateWith;
            if (!string.IsNullOrEmpty(topCompensateWith) && allBodyIds.Contains(topCompensateWith))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{top.Id}' declares onError.compensateWith " +
                    $"'{topCompensateWith}', which is a foreach loop body step -- routing into a loop " +
                    "body from outside it is not supported.");
            }
        }
    }

    /// <summary>
    /// The straightforward native <c>onError</c> mapping: <c>behavior</c>
    /// -&gt; <see cref="WorkflowStep.ErrorBehavior"/> (parsed against the decompiled
    /// <see cref="WorkflowErrorHandling"/> enum -- <c>Retry</c>/<c>Suspend</c>/<c>Terminate</c>/
    /// <c>Compensate</c>), <c>retryInterval</c> -&gt; <see cref="WorkflowStep.RetryInterval"/>, and
    /// <c>compensateWith</c> -&gt; <see cref="WorkflowStep.CompensationStepId"/> (resolved from the
    /// JSON's string stepId to its int id via the same <paramref name="idsByStringId"/> map used for
    /// <c>next</c>/<c>outcomes</c> targets -- decompiling <c>WorkflowStep.CompensationStepId</c>
    /// (<c>WorkflowCore.Models.WorkflowStep</c>, WorkflowCore.dll 3.14.0, ilspycmd) confirms it is a
    /// plain <c>int?</c>, exactly like <c>IStepOutcome.NextStep</c>).
    /// <para>
    /// The engine-enforced <c>maxRetries</c> cap (ADR-0008): when
    /// <paramref name="stepDefinition"/> declares <c>behavior: retry</c> AND a <c>maxRetries</c>, this
    /// also writes a <see cref="StepErrorPolicy"/> into <paramref name="stepErrorPolicyStore"/> keyed
    /// by <c>(workflowId, workflowVersion, intId)</c> -- native <see cref="WorkflowStep"/> has no
    /// <c>MaxRetries</c>/<c>OnExhausted</c> property to carry this on (decompile-confirmed: its only
    /// error-related members are <c>ErrorBehavior</c>/<c>RetryInterval</c>/<c>CompensationStepId</c>),
    /// so the cap lives in this app-registered store instead, read back at runtime by
    /// <see cref="Switchyard.Workflows.ErrorHandling.StepErrorPolicyEnforcer"/> from a host-attached
    /// <c>IWorkflowHost.OnStepError</c> subscription (this loader itself still never touches a host,
    /// per ADR-0001). <c>onExhausted</c> defaults to <see cref="WorkflowErrorHandling.Suspend"/> and
    /// is fail-fast validated against <c>suspend</c>/<c>terminate</c>/<c>compensate</c>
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

        // Symmetric to the onExhausted:compensate check below -- native
        // `behavior: compensate` with no compensateWith target leaves CompensationStepId null, and
        // CompensateHandler has nothing to compensate WITH. Reject at load rather than let it reach
        // that state at runtime.
        if (behavior == WorkflowErrorHandling.Compensate && compensateIntId is null)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares onError.behavior " +
                "'compensate' but no onError.compensateWith target to compensate with.");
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
    /// Resolves <c>onError.onExhausted</c> -- null/empty defaults to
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
    /// Wires the branch shape onto <paramref name="step"/>: <see cref="StepDefinition.OutcomeFrom"/>
    /// as a constant Input (so the DI-constructed <c>SchemaStep</c> emits
    /// <c>ExecutionResult.Outcome(&lt;selected value&gt;)</c> -- the same mechanism), one value-matching
    /// <see cref="ValueOutcome"/> per <see cref="StepDefinition.Outcomes"/> entry, and -- if
    /// <see cref="StepDefinition.Default"/> is set -- a native NOT-any-explicit-key
    /// <c>ExpressionOutcome&lt;object&gt;</c> fallback. See this class's remarks for the decompiled
    /// evidence behind why the fallback is expressed this way rather than reshaping
    /// <c>SchemaStep</c>. Adds NO null-matching outcome -- this method
    /// and the leaf `next` branch in <see cref="BuildStep"/> are mutually exclusive by construction
    /// (leaf and branch step shapes stay disjoint).
    /// <para>
    /// Validates enum-exhaustiveness (<see cref="ValidateEnumExhaustiveness"/>)
    /// BEFORE wiring anything, and -- when <see cref="StepDefinition.Default"/> is absent -- registers
    /// a <see cref="PendingUnmatchedOutcomeGuard"/> instead of leaving the step with no catch-all at
    /// all (the runtime fail-fast net; see <see cref="AppendUnmatchedOutcomeGuards"/>).
    /// </para>
    /// </summary>
    private static void BuildBranchOutcomes(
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
    /// Adds a <see cref="MemberMapParameter"/> to <paramref name="step"/>'s <c>Inputs</c> that
    /// assigns the plain constant string <paramref name="value"/> onto <paramref name="stepBodyType"/>'s
    /// <paramref name="propertyName"/> property -- the constant-expression mechanism. No-op when
    /// <paramref name="value"/> is null/empty (the freshly DI-constructed step body's property
    /// already defaults to null, so there's nothing to carry).
    /// </summary>
    private static void AddConstantInput(WorkflowStep step, Type stepBodyType, string propertyName, string? value)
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
    private static void AddConstantObjectInput(WorkflowStep step, Type stepBodyType, string propertyName, object value)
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

    // ------------------------------------------------------------------------------------------
    // Load-time validation.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Closes the "silently never constructs" footgun at load time instead of leaving it to stall the
    /// workflow at runtime. Decompiling <c>WorkflowCore.Models.WorkflowStep.ConstructBody</c> shows it
    /// does <c>serviceProvider.GetService(BodyType) ?? Activator.CreateInstance(BodyType)</c> (the
    /// Activator fallback requires a PUBLIC PARAMETERLESS constructor) -- so a step type with a
    /// constructor dependency that the consumer forgot to register in DI makes <c>GetService</c> return
    /// null, the parameterless <c>Activator</c> fallback throw, and the step body never get built: the
    /// workflow instance silently stalls at <see cref="WorkflowStatus.Runnable"/> forever, with no
    /// error and no page.
    /// </summary>
    /// <remarks>
    /// A step type is constructible if EITHER condition holds -- DI-registered (DI constructs it) OR
    /// parameterless-constructible (the Activator fallback constructs it); only when NEITHER holds does
    /// runtime construction actually fail, so only that case is rejected here. A parameterless-but-
    /// unregistered step type is perfectly fine (the common/default case for a JSON step with no
    /// constructor dependencies) and must NOT throw.
    /// </remarks>
    private static void ValidateStepConstructible(
        IServiceProviderIsService serviceProviderIsService, Type stepBodyType, StepDefinition stepDefinition,
        string workflowId)
    {
        if (serviceProviderIsService.IsService(stepBodyType))
        {
            return;
        }

        if (stepBodyType.GetConstructor(Type.EmptyTypes) is not null)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Workflow '{workflowId}': step '{stepDefinition.Id}' resolves to step type " +
            $"'{stepBodyType.FullName}', which is neither registered in DI nor has a public " +
            "parameterless constructor. Workflow-core can construct a step body only by DI resolution " +
            "or via a parameterless Activator fallback -- with neither available, the workflow would " +
            "silently stall at runtime instead of failing. Register this step type in DI (it has " +
            "constructor dependencies), or give it a public parameterless constructor.");
    }

    /// <summary>
    /// Structural, schema-independent. Rejects two ambiguous/nonsensical routing
    /// shapes before anything is built: a step declaring BOTH <see cref="StepDefinition.Outcomes"/>
    /// and <see cref="StepDefinition.Next"/> (which routing shape wins is undefined -- and per this
    /// class's remarks a stray null-matching <c>next</c>-outcome would match every branch, every
    /// time, not just the linear case), and a step declaring <see cref="StepDefinition.Outcomes"/>
    /// WITHOUT <see cref="StepDefinition.OutcomeFrom"/> (nothing to route on -- and per the confirmed
    /// hazard, a missing <c>outcomeFrom</c> alongside a present <c>default</c> would otherwise
    /// silently route to <c>default</c> on EVERY execution, never actually branching).
    /// </summary>
    private static void ValidateRoutingShape(StepDefinition stepDefinition, string workflowId)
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

    /// <summary>
    /// Best-effort: validates <see cref="StepDefinition.OutputPath"/>'s SYNTAX against
    /// the same simple-dotted-location grammar <c>SchemaStep</c>'s private <c>WriteAtPath</c>/
    /// <c>ParseSimpleLocationPath</c> enforce at RUNTIME -- via the shared
    /// <see cref="SimpleLocationPathGrammar"/> -- moving a malformed <c>outputPath</c>'s failure from
    /// first EXECUTION to LOAD time.
    /// </summary>
    /// <remarks>
    /// <b>What this does NOT check:</b> this is
    /// syntax-only. It does not verify <c>outputPath</c> is semantically compatible with the step's
    /// OUTPUT schema, because there is no such compatibility to check in the first place --
    /// <c>outputPath</c> names WHERE in the workflow document the whole <c>TOutput</c> object gets
    /// written (a location in the ambient document), not a path INTO the OUTPUT schema itself, so no
    /// OUTPUT-schema property exists for it to resolve against. Nor does this (or anything else in
    /// this loader) validate <c>inputPath</c> against the step's INPUT schema: <c>inputPath</c> is a
    /// pluggable-language QUERY expression (JSONPath or JMESPath, filters/wildcards legitimately
    /// allowed for reads, unlike <c>outputPath</c>'s write-location grammar) evaluated against the
    /// ACCUMULATED workflow document built up by every preceding step's own output -- neither
    /// <see cref="Switchyard.Workflows.Binding.IPathBinder"/> nor <see cref="IStepSchemaProvider"/>
    /// expose a validate-only, document-shape-tracing, or example-generation API that would let this
    /// loader check an arbitrary <c>inputPath</c> expression against the INPUT schema without
    /// actually running it over real data (which load time, by definition, does not have).
    /// </remarks>
    private static void ValidateOutputPathSyntax(StepDefinition stepDefinition, string workflowId)
    {
        var outputPath = stepDefinition.OutputPath;
        if (string.IsNullOrEmpty(outputPath))
        {
            return;
        }

        if (SimpleLocationPathGrammar.TryParse(outputPath, out _, out var failureReason))
        {
            return;
        }

        throw failureReason switch
        {
            SimpleLocationPathGrammar.FailureReason.MissingDollarPrefix => new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outputPath " +
                $"'{outputPath}', which is not a valid JSONPath location: it must start with '$'."),
            SimpleLocationPathGrammar.FailureReason.BareRoot => new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outputPath " +
                $"'{outputPath}', which selects the whole document. Omit outputPath instead of " +
                "using '$' to merge the output at root."),
            SimpleLocationPathGrammar.FailureReason.InvalidCharacters => new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outputPath " +
                $"'{outputPath}', which is not a simple JSONPath location -- filters, wildcards, and " +
                "array indexers are query constructs and are not valid write targets."),
            SimpleLocationPathGrammar.FailureReason.MissingDotAfterDollar => new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outputPath " +
                $"'{outputPath}', which is not a valid JSONPath location: expected '.' after '$'."),
            _ => new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outputPath " +
                $"'{outputPath}', which does not name any property."),
        };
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
    private static void ValidateEnumExhaustiveness(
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

    // ------------------------------------------------------------------------------------------
    // Runtime unmatched-outcome fail-fast.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// One branching step (already built, with its value-matching <see cref="ValueOutcome"/>s
    /// already wired) that declared NO <see cref="StepDefinition.Default"/> -- collected by
    /// <see cref="BuildBranchOutcomes"/> and consumed once, after every JSON-declared step has been
    /// built, by <see cref="AppendUnmatchedOutcomeGuards"/>.
    /// </summary>
    /// <param name="OriginStep">The already-built <see cref="WorkflowStep"/> to append the catch-all onto.</param>
    /// <param name="ExplicitValues">
    /// The SAME <see cref="HashSet{T}"/> instance <see cref="BuildBranchOutcomes"/> populated while
    /// building <paramref name="OriginStep"/>'s value-matching outcomes -- captured by reference into
    /// the guard's <see cref="ExpressionOutcome{TData}"/> predicate exactly like the native
    /// <c>default</c> fallback's own predicate does (see this class's remarks).
    /// </param>
    /// <param name="OriginStepId">The origin step's JSON id -- for the guard's diagnostic message.</param>
    /// <param name="OutcomeFromExpression">The origin step's raw <c>outcomeFrom</c> -- ditto.</param>
    private sealed record PendingUnmatchedOutcomeGuard(
        WorkflowStep OriginStep, HashSet<object> ExplicitValues, string OriginStepId, string OutcomeFromExpression);

    /// <summary>
    /// The runtime fail-fast mechanism: for every <see cref="PendingUnmatchedOutcomeGuard"/>
    /// registered while building the workflow's steps (one per branching step with no <c>default</c>),
    /// appends a synthetic <see cref="UnmatchedOutcomeGuardStep"/> to <paramref name="definition"/>
    /// (sequential int ids starting right after every JSON-declared step's id, so they can never
    /// collide) and wires a native NOT-any-explicit-key <c>ExpressionOutcome&lt;object&gt;</c> from the
    /// origin step onto it -- the SAME "constant predicate, no engine-side resolver" shape
    /// <see cref="BuildBranchOutcomes"/> already uses for an explicit <c>default</c>, just targeting a
    /// step that unconditionally throws instead of a JSON-declared target.
    /// </summary>
    /// <remarks>
    /// This is the chosen mechanism: the enum-exhaustiveness
    /// check (<see cref="ValidateEnumExhaustiveness"/>) already REJECTS a non-exhaustive string-enum
    /// branch with no <c>default</c> at LOAD time -- so by the time this method runs, the only
    /// no-<c>default</c> branches left standing are (a) non-enum/dynamic routing, which cannot be
    /// validated for exhaustiveness at load at all, and (b) enum-exhaustive branches, where this guard
    /// is pure defense-in-depth (e.g. a typo'd/out-of-region <c>outcomeFrom</c> that resolves to
    /// <c>null</c> at runtime despite the schema being exhaustive over the enum's declared values --
    /// null is never one of a C# enum's own values, so it is never "handled" by the exhaustiveness
    /// check, and per this method's remarks it is in NO explicit outcomes key either). Both cases route
    /// here rather than building no next pointer at all. <see cref="UnmatchedOutcomeGuardStep"/>'s own
    /// <see cref="WorkflowStep.ErrorBehavior"/> is forced to <see cref="WorkflowErrorHandling.Terminate"/>
    /// below (native workflow-core's own default is uncapped <c>Retry</c>, ADR-0008's trap) -- so
    /// throwing here reliably ends the INSTANCE in <see cref="WorkflowStatus.Terminated"/>, never a
    /// silent stall and never an infinite retry loop.
    /// </remarks>
    private static void AppendUnmatchedOutcomeGuards(
        WorkflowDefinition definition, List<PendingUnmatchedOutcomeGuard> pendingGuards, string workflowId)
    {
        var nextIntId = definition.Steps.Count;

        foreach (var guard in pendingGuards)
        {
            var guardStepType = typeof(WorkflowStep<>).MakeGenericType(typeof(UnmatchedOutcomeGuardStep));
            var guardStep = (WorkflowStep)Activator.CreateInstance(guardStepType)!;

            var guardIntId = nextIntId++;
            var guardName = $"$$unmatched-outcome-guard::{guard.OriginStepId}";

            guardStep.Id = guardIntId;
            guardStep.Name = guardName;
            guardStep.ExternalId = guardName;

            // Never leave this at workflow-core's own default (uncapped Retry, ADR-0008's trap) --
            // this guard's entire point is to error the INSTANCE once, not stall it or retry forever.
            guardStep.ErrorBehavior = WorkflowErrorHandling.Terminate;

            AddConstantInput(
                guardStep, typeof(UnmatchedOutcomeGuardStep), nameof(UnmatchedOutcomeGuardStep.WorkflowId), workflowId);
            AddConstantInput(
                guardStep, typeof(UnmatchedOutcomeGuardStep), nameof(UnmatchedOutcomeGuardStep.OriginStepId),
                guard.OriginStepId);
            AddConstantInput(
                guardStep, typeof(UnmatchedOutcomeGuardStep), nameof(UnmatchedOutcomeGuardStep.OutcomeFromExpression),
                guard.OutcomeFromExpression);

            definition.Steps.Add(guardStep);

            // Same closure-captured-predicate shape as the native `default` fallback in
            // BuildBranchOutcomes -- matches any OutcomeValue (including null, per this method's
            // remarks) that is not one of the origin step's explicit outcomes keys.
            var explicitValues = guard.ExplicitValues;
            Expression<Func<object, object, bool>> guardPredicate =
                (data, outcomeValue) => !explicitValues.Contains(outcomeValue);

            guard.OriginStep.Outcomes.Add(new ExpressionOutcome<object>(guardPredicate)
            {
                NextStep = guardIntId,
                ExternalNextStepId = guardName,
                Label = "unmatched-outcome-guard",
            });
        }
    }
}
