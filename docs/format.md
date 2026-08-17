# Switchyard Workflow Definition Format (v1)

The v1 JSON workflow-definition format for `Switchyard.Workflows` and how the custom loader maps it to a workflow-core `WorkflowDefinition`. The load-bearing decisions behind it are in `docs/adr/`; the forward plan (control structures, saga blocks, and the rest) is in `ROADMAP.md`.

## 1. Goal

A schema-driven JSON workflow format on unmodified workflow-core 3.14.0, with a custom JSON-to-`WorkflowDefinition` loader that replaces `WorkflowCore.DSL`. The DSL's string-expression binding forces a double-quote foot-gun and (at 1.3.0) carries CVE-2024-51417; the custom loader wires step config as direct setter delegates instead, so the format has no dynamic-LINQ and no quoting.

## 2. Scope

In v1: the JSON format (workflow envelope + leaf steps + branching + error-handling behaviors), the loader mapping to `WorkflowDefinition` with delegate Inputs and native `Outcomes` routing, load-time validation, and a runtime unmatched-outcome policy. The consuming project overrode `System.Linq.Dynamic.Core` to 1.6.0 to kill CVE-2024-51417 while `WorkflowCore.DSL` was still in the solution — see ADR-0004; both the DSL package and that override have since been removed.

Out of v1 (committed follow-ons, tracked in `ROADMAP.md`): multi-step saga/compensation blocks. The control structures (`If`/`While`/`ForEach`/`Parallel`) and the timer primitives (`delay`/`recur`/`schedule`) once deferred here have since landed on the loader, and `WorkflowCore.DSL` has been deleted from the solution entirely — one expression model, no DSL. Event-triggered workflows, lifecycle expansion, and YAML are also out.

## 3. Coexistence (removed)

This section described the v1-era coexist-separate bridge — a given workflow authored in *either* the schema-binding format *or* the `WorkflowCore.DSL` format, never mixed, both registered with the same `IWorkflowHost`. It no longer applies: `WorkflowCore.DSL` has been deleted, so the custom loader is now the only path from a JSON workflow definition to a `WorkflowDefinition` (see §2 and `ROADMAP.md`).

## 4. The v1 format

```json
{
  "id": "order-fulfillment",
  "version": 1,
  "inputLanguage": "jsonpath",
  "steps": [
    {
      "id": "score-order",
      "stepType": "score-order",
      "inputPath": "$.order",
      "outputPath": "$.score",
      "outcomeFrom": "$.score.decision",
      "outcomes": { "approve": "ship", "reject": "cancel" },
      "default": "manual-review",
      "onError": { "behavior": "retry", "retryInterval": "00:00:30" }
    },
    { "id": "ship", "stepType": "ship-order", "inputPath": "$.order", "next": "done" },
    { "id": "cancel", "stepType": "cancel-order", "inputPath": "$.order" }
  ]
}
```

### 4.1 Workflow envelope
- `id` (string, required) — workflow definition id; must be non-empty.
- `version` (int, required) — definition version. New capabilities arrive only as new optional fields in a new version; old definitions keep loading under their version. **This `version` + additive-only evolution is the entire extensibility mechanism** — no extension grab-bags, no pre-added future fields.
- `inputLanguage` (string, optional, default `"jsonpath"`) — the expression language for this workflow's **input-side read expressions** (`inputPath` and `outcomeFrom`). **Workflow-level only; no per-step override.** Resolved via the binder registry (`jsonpath`, `jmespath`; unknown → fail-fast at load). No `linq`. It does **not** govern `outputPath`, which is always JSONPath (see §4.2) — writing is a location operation, not a query, and JMESPath is read-only. Naming the field for its input scope is deliberate: it keeps `outputPath` outside the language selection, so there is no "language honored for only one value" wart and no `jmespath`+`outputPath` conflict to validate.
- `steps` (array, required).

### 4.2 Step
- `id` (string, required, unique in the workflow) — used for wiring targets.
- `stepType` (string, required) — a **logical name** resolved via the app's step-type registry to a `SchemaStep` subclass. Not an assembly-qualified type name.
- `inputPath` (string, optional) — expression (in `inputLanguage`) selecting this step's input slice from the workflow data. Omitted → whole-document bind.
- `outputPath` (string, optional) — a **JSONPath location** where the step's output DTO is written (sets the subtree). **Always JSONPath, independent of `inputLanguage`** — writing is a location, not a query, and JMESPath cannot express a write target. A JSONPath with filters/wildcards is not a valid write target (a single location only). Omitted → the output is merged at the document root.
- **Routing (one of):**
  - `next` (string) — unconditional next step id.
  - `outcomes` (object: value→stepId) + `outcomeFrom` (string expression) — conditional branching. After the step writes its output, the engine evaluates `outcomeFrom` over the workflow data via the workflow's binder; the resulting value is matched against `outcomes` to select the next step. `outcomes` requires `outcomeFrom`, and a step may not declare both `outcomes` and `next`.
  - `default` (string, optional, only with `outcomes`) — the fallback step id when `outcomeFrom`'s value matches no `outcomes` key.
  - A step with none of these ends the workflow.
- `onError` (object, optional) — **step-level** error behavior: `behavior` (one of `retry`|`suspend`|`compensate`|`terminate`), `retryInterval` (TimeSpan string, for retry), `maxRetries` (int, optional, for retry), `compensateWith` (stepId, required for `compensate`), `onExhausted` (one of `suspend`|`terminate`|`compensate`, default `suspend`) — applied when `maxRetries` is reached. `behavior`/`retryInterval`/compensation map to `WorkflowStep.ErrorBehavior`/`RetryInterval`/`CompensationStepId`. **`maxRetries` is NOT a native workflow-core property** — its built-in `Retry` is interval-based and never auto-caps (retries indefinitely). Switchyard enforces the cap: after `maxRetries` retries (i.e. `1 + maxRetries` total attempts), it escalates to `onExhausted`. See ADR-0008 and ADR-0009.

### 4.3 Schemas (step-owned)
Per-step schemas are **not** in the definition. Each registered `SchemaStep` subclass carries its own input/output JSON schema, derived from its DTOs, and the loader looks them up from the registry to validate the definition at load (§6). A **branching step's output schema should declare its routing field as a string-serialized enum** (`StringEnumConverter`); that is what enables load-time branch-exhaustiveness checking (§6). A numeric-serialized routing enum can never match the JSON string `outcomes` keys and is rejected at load.

## 5. Loader mapping (format → WorkflowDefinition)

The loader constructs a `WorkflowDefinition` programmatically — no `WorkflowCore.DSL`, no dynamic-LINQ:
- Resolve `stepType` → `SchemaStep` subclass via the step-type registry.
- Build each `WorkflowStep`; carry `inputPath`/`outputPath`/`outcomeFrom` onto the step via **constant-expression setter Inputs** (`(step, data) => step.InputPath = "$.order"`) — plain JSON values, no string-expression parsing, no quotes.
- Resolve the workflow's `inputLanguage` to an `IPathBinder` **once, at load** (unknown language → fail-fast), and inject that binder into each step's `Binder` property as a constant Input. The step carries a ready-to-use binder; it never re-resolves a language at runtime. `outputPath` writes are always JSONPath regardless.
- Branching: build `WorkflowStep.Outcomes` from **constant match-value delegates** (`_ => "approve"`) with resolved next-step ids; `default` is a catch-all outcome matching any value not covered by an explicit key. Routing is workflow-core's native `Outcomes` matching — the engine does it, the loader only populates it (see ADR-0007).
- Outcome production: the `SchemaStep` base, after `Execute` and write-output, evaluates `outcomeFrom` via the binder over the post-output data and returns `ExecutionResult.Outcome(value)`; with no `outcomeFrom`, `ExecutionResult.Next()`.
- `onError` → `WorkflowStep.ErrorBehavior`/`RetryInterval`/`CompensationStepId`, plus the `maxRetries`/`onExhausted` policy recorded for the host-attached enforcer (ADR-0009).

## 6. Load-time validation

At load, the loader fails with a diagnostic (naming the workflow/step) when:
- any `stepType` is not registered, or a step type is neither DI-registered nor parameterless-constructible;
- an envelope `id` is empty, or a step declares both `outcomes` and `next`, or `outcomes` without `outcomeFrom`;
- any `next`/`outcomes`/`default`/`compensateWith` target names a step id that does not exist;
- **branch exhaustiveness:** when a branching step's `outcomeFrom` targets a string-serialized enum in its output schema, every `outcomes` key must be a valid enum value and every enum value must be handled (or a `default` present) — `switch`-style exhaustiveness without routing in code, the payoff of step-owned schemas.

Path-vs-schema compatibility is only partial in v1: `outputPath` syntax is validated, but full `inputPath`-vs-schema compatibility is a committed follow-on (no tractable path-into-schema API yet — see `ROADMAP.md`).

## 7. Runtime policy — unmatched outcome

If `outcomeFrom` yields a value in no `outcomes` key: route to `default` if present; otherwise **fail-fast** — the workflow instance is terminated with a diagnostic naming the step and the unmatched value. Never a silent stall: workflow-core's own no-match behavior is to stop with no next pointer (a silent-2am-page failure), so the loader wires a synthetic guard that forces termination instead.

## 8. Expression model (the forward commitment)

JSONPath/JMESPath is *the* expression language, via the binder registry. This is committed rather than incidental: it must carry into the control-structure conditions of the follow-on (JMESPath supplies the boolean predicates `If`/`While` need and the projections `ForEach` needs), so the DSL can eventually be dropped for one consistent expression model. v1 does not implement control structures, but commits to the expression model they will use.
