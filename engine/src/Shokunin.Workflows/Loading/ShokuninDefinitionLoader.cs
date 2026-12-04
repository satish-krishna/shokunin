using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Json;
using Shokunin.Workflows.Loading.Shapes;
using Shokunin.Workflows.Paths;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Models;
using WorkflowCore.Primitives;

namespace Shokunin.Workflows.Loading;

/// <summary>
/// Parses the v1 JSON workflow-definition format (leaf routing and branching) into a registrable
/// <see cref="WorkflowDefinition"/>, entirely via public workflow-core model types. This
/// is the custom loader that replaced the former <c>WorkflowCore.DSL</c> package (now removed
/// entirely from the solution): NO dynamic-LINQ, NO quoted-string Inputs anywhere in this class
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
/// <c>Shokunin.Workflows.Steps.SchemaStep</c> needs, since the loader never holds the step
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
/// Shokunin-layer resolver were needed; both outcome kinds are unmodified public workflow-core model
/// types sitting side by side in the same <c>step.Outcomes</c> list.
/// </para>
/// </description></item>
/// </list>
/// </remarks>
public class ShokuninDefinitionLoader
{
    private readonly IStepTypeRegistry _stepTypes;
    private readonly IStepErrorPolicyStore _stepErrorPolicyStore;
    private readonly IStepSchemaProvider _schemaProvider;
    private readonly IBinderRegistry _binderRegistry;
    private readonly IServiceProviderIsService _serviceProviderIsService;
    private readonly IStepShapeStrategy _foreachStrategy;
    private readonly IStepShapeStrategy _ifStrategy;
    private readonly IStepShapeStrategy _whileStrategy;
    private readonly IStepShapeStrategy _parallelStrategy;
    private readonly IStepShapeStrategy _delayStrategy;
    private readonly IStepShapeStrategy _recurStrategy;
    private readonly IStepShapeStrategy _scheduleStrategy;
    private readonly IStepShapeStrategy _waitForStrategy;
    private readonly IStepShapeStrategy _publishEventStrategy;
    private readonly IStepShapeStrategy _schemaStrategy;
    private readonly IReadOnlyList<IStepShapeStrategy> _strategies;

    /// <summary>
    /// <paramref name="stepErrorPolicyStore"/> is REQUIRED, not optional -- the engine-enforced
    /// <c>maxRetries</c> cap (ADR-0008) has no native Workflow-Core home to live in
    /// (<see cref="WorkflowStep"/> has no <c>MaxRetries</c>/<c>OnExhausted</c> property), so
    /// <see cref="Load"/> writes any step's <c>onError.maxRetries</c> policy here as it parses. A
    /// nullable/optional store would let a workflow declare <c>maxRetries</c> and have it silently
    /// ignored with no store to write it into -- exactly the "silent no-op" this constructor refuses
    /// to allow. See <see cref="Shokunin.Workflows.ErrorHandling.StepErrorPolicyEnforcer"/> for the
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
    /// injected into every step's <c>Binder</c> property (see <see cref="SchemaStepBuilder.BuildStep"/>), so
    /// <c>SchemaStep</c> no longer re-resolves it from a registry on every execution.
    /// </para>
    /// <para>
    /// IMPORTANT: <see cref="Load"/> also writes any step's
    /// <c>onError.maxRetries</c> policy into <paramref name="stepErrorPolicyStore"/>, which
    /// <see cref="Shokunin.Workflows.ErrorHandling.StepErrorPolicyEnforcer"/> reads back at
    /// runtime -- if the store instance passed HERE differs from the one the enforcer resolves via
    /// DI, the cap silently degrades to native-uncapped retry with no error at all. The safe pattern
    /// is to register this loader itself as a DI singleton (<c>services.AddSingleton&lt;ShokuninDefinitionLoader&gt;()</c>)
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
    public ShokuninDefinitionLoader(
        IStepTypeRegistry stepTypes, IStepErrorPolicyStore stepErrorPolicyStore, IStepSchemaProvider schemaProvider,
        IBinderRegistry binderRegistry, IServiceProviderIsService serviceProviderIsService)
    {
        _stepTypes = stepTypes ?? throw new ArgumentNullException(nameof(stepTypes));
        _stepErrorPolicyStore = stepErrorPolicyStore ?? throw new ArgumentNullException(nameof(stepErrorPolicyStore));
        _schemaProvider = schemaProvider ?? throw new ArgumentNullException(nameof(schemaProvider));
        _binderRegistry = binderRegistry ?? throw new ArgumentNullException(nameof(binderRegistry));
        _serviceProviderIsService = serviceProviderIsService ?? throw new ArgumentNullException(nameof(serviceProviderIsService));

        _foreachStrategy = new ForeachStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);
        _ifStrategy = new IfStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);
        _whileStrategy = new WhileStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);
        _parallelStrategy = new ParallelStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);
        _delayStrategy = new DelayStrategy();
        _recurStrategy = new RecurStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);
        _scheduleStrategy = new ScheduleStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);
        _waitForStrategy = new WaitForStrategy();
        _publishEventStrategy = new PublishEventStrategy();
        _schemaStrategy = new SchemaStepStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);
        // Foreach/If/While/Parallel/Delay/Recur/Schedule/WaitFor/PublishEvent FIRST -- order is the
        // precedence; SchemaStepStrategy.Handles is always true, so it is the fallback for every step
        // shape no other strategy claims.
        _strategies = new IStepShapeStrategy[]
        {
            _foreachStrategy, _ifStrategy, _whileStrategy, _parallelStrategy, _delayStrategy, _recurStrategy,
            _scheduleStrategy, _waitForStrategy, _publishEventStrategy, _schemaStrategy,
        };
    }

    private IStepShapeStrategy StrategyFor(StepDefinition step) => _strategies.First(s => s.Handles(step));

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

        var parsed = JsonSerializer.Deserialize<ShokuninDefinition>(json, ShokuninJsonOptions.DefinitionLoader)
            ?? throw new InvalidOperationException("The workflow definition JSON deserialized to null.");

        // [JsonRequired] + RespectNullableAnnotations only rejects an absent/null "id" -- an empty or
        // whitespace-only string still deserializes successfully and would otherwise reach
        // IWorkflowRegistry.RegisterWorkflow as a nonsensical empty definition id.
        if (string.IsNullOrWhiteSpace(parsed.Id))
        {
            throw new InvalidOperationException("Workflow definition 'id' must not be empty or whitespace.");
        }

        Metadata.WorkflowMetadataValidator.Validate(parsed.Metadata, parsed.Id);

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

        // Shape-marker exclusivity (ShapeMarkerValidation) runs FIRST, before StrategyFor is ever
        // called (including here, in the very next block) -- StrategyFor's own
        // `_strategies.First(Handles)` is exactly the silent first-wins pick this check exists to
        // preempt, so it must run ahead of the flatten loop below, not merely ahead of each
        // strategy's own ValidateDefinition/Build.
        ShapeMarkerValidation.Validate(parsed, parsed.Id);

        // Flatten to id order: each top-level step, and -- immediately after a foreach container --
        // its body steps (StrategyFor(top).ChildSteps(top); a plain schema step's ChildSteps is
        // always empty). This gives every step (top-level and body) a sequential int id in the flat
        // WorkflowDefinition.Steps space, keeps a foreach container's first body at container.Id + 1
        // (workflow-core's own Do convention), and lets body-internal `next` resolve through one map.
        // The first step (index 0 of the flattened list) is the entry point and therefore already
        // gets Id == 0 -- no special-casing.
        var flat = new List<StepDefinition>();
        foreach (var top in parsed.Steps)
        {
            flat.Add(top);
            flat.AddRange(StrategyFor(top).ChildSteps(top));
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

        var definition = new WorkflowDefinition
        {
            Id = parsed.Id,
            Version = parsed.Version,
            DataType = typeof(JsonObject),
        };

        // Branching steps with no `default` get a synthetic runtime fail-fast guard
        // appended AFTER all JSON-declared steps (see AppendUnmatchedOutcomeGuards) -- collected here
        // as BuildStep/BuildBranchOutcomes walk the JSON so the guard steps' sequential int ids never
        // collide with a JSON-declared step's id.
        var pendingGuards = new List<PendingUnmatchedOutcomeGuard>();

        var ctx = new LoadContext
        {
            WorkflowId = parsed.Id,
            WorkflowVersion = parsed.Version,
            Binder = resolvedBinder,
            IdsByStringId = idsByStringId,
            Definition = definition,
            PendingGuards = pendingGuards,
            Parsed = parsed,
            // A namespace strictly above every flat-reserved id (see LoadContext.NextSyntheticId's own
            // remarks) -- ScheduleStrategy is the only current consumer, minting one extra id per
            // `schedule` block for its deferred WorkflowStep<Schedule> (the flat list only ever reserved
            // ONE slot for that JSON step, matching every other container's 1-id-per-JSON-step
            // convention).
            NextSyntheticId = idsByStringId.Count,
        };

        // Every strategy's ValidateDefinition runs as a pre-pass, in _strategies order (foreach
        // first), BEFORE any WorkflowStep is built. For ForeachStrategy this validates every
        // container's own shape (e.g. also declaring 'outcomes', which it rejects outright as "a
        // container, not a branch point") -- see ForeachStrategy.ValidateDefinition's own remarks for
        // why a container that is itself malformed must be reported with its own diagnostic, not
        // shadowed by the body-routing check. ForeachStrategy's shape check runs again per-container
        // inside its own Build during the main build loop below -- redundant but harmless (pure
        // validation, no side effects); this pre-pass only exists to establish precedence, not to
        // replace that call. SchemaStepStrategy's ValidateDefinition is a no-op -- called for symmetry.
        foreach (var strategy in _strategies)
        {
            strategy.ValidateDefinition(ctx);
        }

        // Cross-container body routing (ContainerBodyRouting) runs once here, AFTER every
        // container's own shape pre-pass above and BEFORE any WorkflowStep is built -- it spans all
        // container kinds (foreach/if/while) and needs the full picture (every container's `do` list
        // AND every top-level step's routing) up front, which no single per-container validation has
        // access to on its own. Orchestrator-owned (not per-strategy) to avoid 3x redundant validation
        // and mis-ownership now that it spans all container kinds.
        ContainerBodyRouting.Validate(parsed, parsed.Id);

        foreach (var step in parsed.Steps)
        {
            StrategyFor(step).Build(step, ctx);
        }

        AppendUnmatchedOutcomeGuards(definition, pendingGuards, parsed.Id);

        return definition;
    }

    // ------------------------------------------------------------------------------------------
    // Runtime unmatched-outcome fail-fast.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// The runtime fail-fast mechanism: for every <see cref="PendingUnmatchedOutcomeGuard"/>
    /// registered while building the workflow's steps (one per branching step with no <c>default</c>),
    /// appends a synthetic <see cref="UnmatchedOutcomeGuardStep"/> to <paramref name="definition"/>
    /// (sequential int ids starting right after every JSON-declared step's id, so they can never
    /// collide) and wires a native NOT-any-explicit-key <c>ExpressionOutcome&lt;object&gt;</c> from the
    /// origin step onto it -- the SAME "constant predicate, no engine-side resolver" shape
    /// <see cref="SchemaStepBuilder.BuildBranchOutcomes"/> already uses for an explicit <c>default</c>, just targeting a
    /// step that unconditionally throws instead of a JSON-declared target.
    /// </summary>
    /// <remarks>
    /// This is the chosen mechanism: the enum-exhaustiveness
    /// check (<see cref="SchemaStepBuilder.ValidateEnumExhaustiveness"/>) already REJECTS a non-exhaustive string-enum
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

            StepInputs.AddConstantInput(
                guardStep, typeof(UnmatchedOutcomeGuardStep), nameof(UnmatchedOutcomeGuardStep.WorkflowId), workflowId);
            StepInputs.AddConstantInput(
                guardStep, typeof(UnmatchedOutcomeGuardStep), nameof(UnmatchedOutcomeGuardStep.OriginStepId),
                guard.OriginStepId);
            StepInputs.AddConstantInput(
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
