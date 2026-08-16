# `while` and `if` Loader Ports — Design

**Status:** Approved design, pre-implementation
**Date:** 2026-08-16
**Branch:** `feat/while-if-ports` (off `main` at `efce53d`, which includes the merged strategy-layer refactor, PR #5)

## Purpose

Add the `while` and `if` control structures to the loader, as two new `IStepShapeStrategy` implementations on the merged strategy layer. Two of the remaining control-structure ports (with `parallel`) before `WorkflowCore.DSL` can be deleted. They introduce one genuinely new binding mechanism — a JMESPath-to-**bool** predicate — that `foreach` (JMESPath-to-array) never exercised.

Both reuse the stock `WorkflowCore.Primitives.If` / `WorkflowCore.Primitives.While` primitives (no fork). Verified against the version-pinned source at `D:\Repos\workflow-core` (tag `v3.14.0`, matching the pinned package; read-only reference, not built against).

## Scope decisions (settled during brainstorming)

1. **`if` is then-only.** The stock `If` primitive evaluates its `Condition` once at entry: true -> run the body once, false -> skip to `next`. There is no native `else`; `else` is deferred (expressible as two `if`s, or a future enhancement).
2. **`while` is unbounded in v1.** The stock `While` primitive loops while `Condition` holds, re-evaluating it each iteration. v1 adds NO max-iterations guard — an infinite loop is the author's responsibility, documented prominently. (A bounded-while is a natural later add, exactly as `maxRetries` followed native uncapped retry.)
3. **Bodies are leaf-only** (no nested `if`/`while`/`foreach` inside a body), matching `foreach` v1. This keeps the orchestrator's single-level `ChildSteps` flatten intact (strategy caveat #2); nested containers are a separate cross-cutting effort.
4. **`while`/`if` bodies are plain `SchemaStep`s** binding and writing `Data` normally — NOT item-mode, NOT `Discarded`, no `RunParallel`. This makes them *simpler* than `foreach` bodies. (A `while` body MUST write `Data` — else the re-evaluated predicate never changes and the loop never terminates. This is a consequence, not a choice.)
5. **A non-boolean predicate resolution TERMINATES the instance** (fail-fast), never silent-false and never uncapped-retry. See the predicate section.

## The strategies

`IfStrategy` and `WhileStrategy` are container strategies alongside `ForeachStrategy`, inserted into the loader's `_strategies` list BEFORE the always-true `SchemaStepStrategy` fallback (caveat #1). Two new `string?` fields on `StepDefinition`: `If`, `While`.

- **`Handles`** -> `step.If is not null` / `step.While is not null`.
- **`ChildSteps`** -> the `Do` body (single-level).
- **`ValidateDefinition`** -> `stepType` marker check (`"if"`/`"while"`, case-insensitive, rejected otherwise — like `"foreach"`); non-empty predicate; non-empty `do`; leaf-only bodies (reject a body step carrying `if`/`while`/`foreach`/`outcomes`/`outcomeFrom`); and body-routing-scope (see shared generalization below).
- **`Build`** -> a `WorkflowStep<If>` / `WorkflowStep<While>` with: `Condition` wired from the predicate delegate; `ErrorBehavior = WorkflowErrorHandling.Terminate` (for the non-bool fail-fast); `Children = [first body step id]`; and a null-matching post-container `ValueOutcome` -> `next`. Body steps are built via `SchemaStepBuilder.BuildStep` with NO `BindsFromItem`/`OutputMode` overrides — ordinary `Data`-binding, `Data`-writing steps.

These are thinner than `ForeachStrategy`: no item-mode, no discarded-output, no parallel toggle. The only new machinery is the predicate.

## JSON schema

Same marker-plus-expression shape as `foreach`:

```json
{ "id": "maybeNotify", "stepType": "if",    "if":    "<predicate>", "do": [ ...leaf body... ], "next": "after" }
{ "id": "drainQueue",  "stepType": "while", "while": "<predicate>", "do": [ ...leaf body... ], "next": "after" }
```

- `stepType` — enforced marker `"if"` / `"while"` (any other value rejected).
- `if` / `while` — the predicate expression, in the workflow's `inputLanguage`, resolving to a JSON boolean.
- `do` — the leaf-only body, non-empty.
- `next` — the post-container continuation (optional; the container may be the last step).

Inside `do`, a body step's `inputPath` binds against the whole `Data` document (there is no per-item context, unlike `foreach`).

## The predicate

The `if`/`while` field is wired as the primitive's `Condition` (a `bool`) via a `MemberMapParameter` whose source lambda evaluates the predicate over `Data`:

```
data => <convert-to-bool>( binder.Select((JObject)data, predicateExpr) )
```

the same `MemberMapParameter`-plus-delegate mechanism `foreach` uses for `Collection`, bool-typed. Because workflow-core re-applies a step's Inputs before every `Run` (`WorkflowExecutor.ExecuteStep`, `AssignInput`), `While` re-evaluates the predicate against the current `Data` each iteration with no extra machinery.

### Language asymmetry (author-facing, document loudly)

The predicate resolves to a JSON boolean, but how expressively depends on `inputLanguage`:

- **JMESPath** is an expression language: it computes a boolean inline — `order.total > \`100\``, `status == 'ready'`, `length(items) > \`0\``. `binder.Select` returns a `JValue(bool)`.
- **JSONPath** (Newtonsoft `SelectToken`) is a path language: it cannot compute `total > 100`. A JSONPath predicate must POINT AT an existing boolean in `Data` (`$.order.approved`) — meaning a prior step computed it.

This is inherent to the languages, not a Switchyard limitation, but a JSONPath author will reach for `total > 100` and it will not work — so it must be prominent in user docs.

### Non-boolean resolution terminates the instance (verified mechanism)

The predicate must resolve to a JSON boolean. Any other resolution — wrong type, `null`, or no-match — makes the `Condition` delegate throw an `InvalidOperationException` naming the step and the predicate expression. Because the `If`/`While` step carries `ErrorBehavior = Terminate`, the instance ends `Terminated` (loud, once), NOT silent-false and NOT the uncapped-retry trap (ADR-0009).

Verified end-to-end against `v3.14.0` source: a throw during Input assignment (`WorkflowExecutor.cs:180`, `input.AssignInput`) is inside the executor's `try/catch` (`WorkflowExecutor.cs:77-84`), which routes to `ExecutionResultProcessor.HandleStepException`; that computes `errorOption = step.ErrorBehavior ?? default` (`:126`) and dispatches to `TerminateHandler`, which sets `workflow.Status = Terminated` (`TerminateHandler.cs:23`). So an Input-assignment throw honors the step's `ErrorBehavior` — no wrapper step needed. This is the same `ErrorBehavior=Terminate` trick `UnmatchedOutcomeGuardStep` already uses.

Consequence: the v1 container step's error behavior is forced to `Terminate` (a non-bool predicate is a bug, not retryable). An author-declared `onError` on a container step is out of scope for v1.

## Shared body-routing generalization

`foreach` already has `ValidateForeachBodyRouting` (a body step's routing must stay within its own container scope — no `next`/`outcomes`/`default`/`compensateWith` crossing the boundary, either direction). `if`/`while` bodies have the identical concern. Rather than copy it three times, **generalize it into a shared `ContainerBodyRouting` validation** used by all three container strategies. It stays single-level (leaf-only bodies), so this is a clean extract-and-reuse from the just-shipped foreach code, not a new capability.

## Testing

Through `SwitchyardDefinitionLoader.Load(json)`, in-memory host, reusing the established harness:

- **New binder check:** `JmesPathBinder.Select` returns a bool-convertible token for a boolean JMESPath expression (first test).
- **`if`:** true predicate runs the body once and continues to `next`; false predicate skips the body and goes straight to `next`.
- **`while`:** a `Data`-mutating body flips the predicate and the loop exits (a test proving a body that makes progress terminates — since there is no guard); assert the body ran the expected number of times.
- **Terminate-on-non-bool:** a predicate resolving to a non-bool ends the instance `Terminated` (not Complete, not hung), with a diagnostic naming the step.
- **Validation:** reject wrong `stepType`, empty predicate, empty `do`, a nested container in a body, and body routing that escapes the container.
- **Regression:** the existing 93 tests stay green (additive strategies; `SchemaStepStrategy` fallback and `ForeachStrategy` unchanged except the routing-validation extract, which must preserve foreach's exact diagnostics).

## Out of scope (v1)

- `else` on `if` (then-only).
- Bounded `while` / max-iterations guard (unbounded, documented).
- Nested containers in a body (leaf-only bodies).
- Author-declared `onError` on a container step (error behavior forced to `Terminate`).
- `parallel` (the remaining port) and the eventual `WorkflowCore.DSL` deletion.

## References

- Strategy layer: `IStepShapeStrategy`, `LoadContext`, `ForeachStrategy`, `SchemaStepBuilder` (Loading/, merged PR #5). The two contract caveats (list-order precedence, single-level flatten) apply.
- Version-pinned workflow-core source: `D:\Repos\workflow-core` @ `v3.14.0` — `Primitives/If.cs`, `Primitives/While.cs`, `Services/WorkflowExecutor.cs`, `Services/ExecutionResultProcessor.cs`, `Services/ErrorHandlers/TerminateHandler.cs`.
- ADR-0007 (native outcomes routing), ADR-0008/0009 (error-handling / silent-failure traps), ADR-0005 (path binding, no LINQ).
