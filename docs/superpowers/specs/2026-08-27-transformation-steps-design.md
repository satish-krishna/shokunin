# Transformation steps — design

**Status:** design, not built. Second of three related specs; depends on the domain versioning model.

**Build order:** after Slice 5 (auth) and after the domain versioning model.

## The problem

The engine has two concrete step bodies today: `HttpCallStep` in `Shokunin.Workflows.Http` and `KataLaunchStep` in the Workflows service module. Neither reshapes data, and nothing in the system renders text.

Two distinct needs, deliberately kept distinct because their outputs differ:

- **Text.** Building a prompt, a message body, a Markdown document, a command line. The output is a string and something downstream consumes it as a string.
- **Structured.** Reshaping one JSON document into another: taking an entity's data and producing the request body for an outbound call, or taking a response body and producing the shape the next step expects. The output is a JSON document.

`SchemaStep<TInput, TOutput>` already binds typed DTOs over the instance `JObject` through `IPathBinder`, so a step that *consumes* bound input is a solved problem. What is missing is a step whose whole job is producing a new document or a new string from the current one.

## Why not JMESPath, which is already here

JMESPath is a query language. Multiselect hashes do not nest comfortably, there is effectively no string manipulation, and conditionals and defaults get awkward quickly. It is well suited to a guard returning a boolean, which is exactly what `TransitionResolver` uses it for, and poorly suited to constructing a request body. This is not a criticism of ADR-0017's choice; it is a statement that guards and transformations are different jobs.

## Why not JSONata

Rejected on failure semantics. An unmatched path evaluates to undefined and propagates silently rather than failing, so a transformation feeding a persisted write can quietly produce a document with fields missing rather than an error. Silent-empty is the worst available failure mode for a step whose output becomes entity state. Its error messages are also poor, which matters when the author is a domain expert rather than the person who wrote the engine.

## The decision

**Scriban for both step types, from one engine and one dialect.**

- `TransformTextStep` renders a Scriban template to a string.
- `TransformJsonStep` evaluates a Scriban script whose result is an object, and converts that result to a `JObject`.

The second is the part that needs proving, and it is the one thing in this spec that is not yet established fact. The naive approach — render a JSON document as text and parse it — is explicitly rejected: it reintroduces escaping, number-versus-string coercion, and null-handling hazards, in a codebase that already fights that class of problem in ADR-0006's scoped serializer and in issue #30's `JTokenWriter`/`JTokenReader` reasoning. Evaluating to a script object and converting keeps the whole path structured.

### Required spike, before implementation

Whether Scriban's expression evaluation is ergonomic for building nested documents is an open question this design does not pretend to answer. The spike is small and its output is an answer, not code:

- Can a script produce a nested object and array literal result that converts cleanly to `JObject`, preserving numeric types, booleans, and nulls?
- What happens on a missing source path: null, empty, or an error? A silent null here would reproduce the exact JSONata failure mode this design rejected JSONata for, and would need an explicit strict mode.
- How are errors surfaced, and do they name the line and the expression?

If the answer is bad, the decision reopens rather than being worked around, and this section is where that would be recorded.

## Shape

Two step types registered through the existing `IStepTypeRegistry`. No new strategy mechanism is introduced: the registry already maps a logical `stepType` name to a concrete type and fails fast at load on an unknown name, which is exactly the extension point this needs.

Both live in a new `Shokunin.Workflows.Scriban` assembly, referenced by a host that wants them and never auto-discovered. This mirrors `Shokunin.Workflows.Http` and the per-provider adapters of ADR-0021: an optional integration is its own package, chosen at the composition root.

Statecharts get both step types for free. `WorkflowActivityLauncher.Launch` starts a state's activity as a real workflow-core workflow, so a statechart activity is already a workflow composed of registered steps. Nothing at the statechart layer changes.

Templates are referenced from a definition by **alias**, resolved through the domain manifest to a pinned transformation artifact. No template text is inlined in a step's config: inlining would put the template outside the artifact that versions it, and reuse across domains was the reason the manifest exists.

## Determinism is a hard constraint

Pinning gives reproducible replay only if the engine itself is deterministic. ADR-0022's crash recovery deliberately re-runs the side-effecting half of a transition, and `TransformJsonStep` produces data that gets persisted.

Therefore the Scriban execution context must have non-deterministic builtins removed rather than merely discouraged — `date.now` and anything else reading ambient clock, environment, or randomness. A template that needs the current time takes it as an input bound by the caller, so the value is recorded in workflow data and a replay sees the same one.

This should be enforced by construction in the context the steps build, and proven by a test that asserts a template calling a banned function fails at load rather than at run.

## Load-time validation

Templates compile at definition load, not at first execution, matching the loader's existing fail-fast philosophy — `ValidateStepConstructible` and `IStepTypeRegistry`'s unknown-name throw both exist so a JSON mistake surfaces at `Load()` rather than silently stalling an instance. A template with a syntax error should fail the same way.

## Error handling

A failed transformation is a step failure. Both step types get `ErrorBehavior = Terminate`, never workflow-core's default of uncapped retry — ADR-0009's trap, which every loader-built shape already forces away from.

A missing source path must be an explicit, configured choice rather than an accident, and the spike above determines what the default can be. The design's position is that strict-by-default is correct for `TransformJsonStep`, because its output is persisted; a lenient mode, if offered, is opt-in per template.

## Testing

- Round-trip: a template plus a source document produces the expected document, with numeric, boolean and null types preserved rather than stringified.
- A missing source path behaves as configured, proven both ways.
- A banned non-deterministic builtin fails at load, watched failing before the guard is added.
- A template syntax error fails at `Load()`, not at run.
- The same template pinned at `@3` keeps producing the same output after `@4` is published — the reproducibility property, and the direct reason transformations are pinned.
- Both step types run under a statechart activity end to end, on both providers, using the dual-provider seam now in `Shokunin.Statecharts.Durable.Tests`.

## Deliberately excluded

- No inline template text in step config. Aliases only.
- No second templating engine. If Scriban proves wrong for the structured case, the decision reopens rather than acquiring a second dialect beside it.
- No transformation of workflow data outside a step. Transformations are steps, so their inputs and outputs are visible in the instance data and in the audit trail.
