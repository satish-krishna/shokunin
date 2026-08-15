# Schema-Binding Definition Format + Custom Loader — Design Spec

**Status:** Design, pending review. Feeds a loader implementation/spike plan.
**Date:** 2026-08-15
**Depends on:** the proven foundation in `FINDINGS.md` (no-fork JObject persistence, `SchemaStep` binding, JSONPath/JMESPath binder registry, JSON-definition loading of leaf chains, scoped serializer).

## 1. Goal

The engine is named **Switchyard**; all engine code lives under the `Switchyard.*` namespace. (The `WorkflowBinding.Spike.*` code from the four foundation spikes is throwaway proof — Switchyard is the real engine, its proven patterns ported into `Switchyard.*`, not copied.)

Define the **v1 JSON workflow-definition format** for a schema-driven orchestration engine (Switchyard) on unmodified Workflow-Core 3.14.0, and the **custom JSON→`WorkflowDefinition` loader** that maps it — replacing `WorkflowCore.DSL`'s string-expression path (which forces the double-quote foot-gun and, at 1.3.0, carries CVE-2024-51417). The loader wires step config as **direct setter delegates**, so there is no dynamic-LINQ and no quoting in the new format.

## 2. Scope

**In v1:**
- The JSON definition format: workflow envelope + leaf steps + branching + error-handling behaviors.
- The custom loader mapping that format to `WorkflowDefinition` with delegate Inputs and native `Outcomes` routing.
- Load-time validation and a runtime unmatched-outcome policy.
- A transitive dependency override: `System.Linq.Dynamic.Core` → 1.6.0 (kills CVE-2024-51417 while `WorkflowCore.DSL` remains for control structures).

**Out of v1 (committed follow-on, not speculative):**
- **Control structures** (`While`/`If`/`ForEach`/`Parallel`/`Schedule`/`Recur`) **and Saga compensation blocks** (a Saga is a multi-step compensation *container* — composite-shaped, so it travels with the control structures, not with v1's step-level `onError`). Until the custom loader is proven, these are authored in `WorkflowCore.DSL` (coexist-separate). The committed end-state is that the custom loader reimplements them using the *same* JSONPath/JMESPath expression model, after which `WorkflowCore.DSL` (and the 1.6.0 override) is dropped entirely — one expression language, no DSL.
- Event-triggered workflows, lifecycle expansion, YAML.

## 3. Coexistence (v1 bridge)

**Coexist-separate.** A given workflow is authored in *either* the new schema-binding format *or* the `WorkflowCore.DSL` format — not mixed. Both register with the same `IWorkflowHost`. Need a control structure in v1? Author that workflow in the DSL. The bridge is temporary; see the committed follow-on above.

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
- `id` (string, required) — workflow definition id.
- `version` (int, required) — definition version; the loader validates strictly against this version's schema. New capabilities arrive only as new optional fields in a new version; old definitions keep loading under their version. **This `version` + additive-only evolution is the entire extensibility mechanism** — no extension grab-bags, no pre-added future fields.
- `inputLanguage` (string, optional, default `"jsonpath"`) — the expression language for this workflow's **input-side read expressions** (`inputPath` and `outcomeFrom`). **Workflow-level only; no per-step override.** Resolved via the binder registry (`jsonpath`, `jmespath`; unknown → fail-fast at load). No `linq`. It does **not** govern `outputPath`, which is always JSONPath (see §4.2) — writing is a location operation, not a query, and JMESPath is read-only. Naming the field for its input scope is deliberate: it keeps `outputPath` cleanly outside the language selection, so there is no "language honored only for one value" wart and no `jmespath`+`outputPath` conflict to validate.
- `steps` (array, required).

### 4.2 Step
- `id` (string, required, unique in the workflow) — used for wiring targets.
- `stepType` (string, required) — a **logical name** resolved via the app's step-type registry to a `SchemaStep` subclass. Not an assembly-qualified type name.
- `inputPath` (string, optional) — expression selecting this step's input slice from the workflow data. Omitted → whole-document bind.
- `outputPath` (string, optional) — a **JSONPath location** where the step's output DTO is written (sets the subtree). **Always JSONPath, independent of `inputLanguage`** — writing is a location, not a query, and JMESPath cannot express a write target. A JSONPath with filters/wildcards is not a valid write target (a single location only). Omitted → merge at root (current `SchemaStep` behavior).
- **Routing (one of):**
  - `next` (string) — unconditional next step id.
  - `outcomes` (object: value→stepId) + `outcomeFrom` (string expression) — conditional branching. After the step writes its output, the engine evaluates `outcomeFrom` over the workflow data via the workflow's binder; the resulting value is matched against `outcomes` to select the next step.
  - `default` (string, optional, only with `outcomes`) — the fallback step id when `outcomeFrom`'s value matches no `outcomes` key.
  - A step with none of these ends the workflow.
- `onError` (object, optional) — **step-level** error behavior: `behavior` (one of `retry`|`suspend`|`compensate`|`terminate`), `retryInterval` (TimeSpan string, for retry), `maxRetries` (int, optional, for retry), `compensateWith` (stepId, for compensate), `onExhausted` (one of `suspend`|`terminate`|`compensate`, default `suspend`) — the behavior applied when `maxRetries` is reached. Maps `behavior`/`retryInterval`/compensation to `WorkflowStep.ErrorBehavior`/`RetryInterval`/`CompensationStepId`. **`maxRetries` is NOT a native Workflow-Core property** — its built-in `Retry` is interval-based and does not auto-cap (retries indefinitely). Switchyard enforces the cap via `ExecutionPointer.RetryCount` and escalates to `onExhausted` when the count reaches `maxRetries`. (Multi-step Saga compensation *blocks* are out of v1 — see §2.)

### 4.3 Schemas (step-owned)
Per-step input/output JSON schemas are **not** in the definition. Each registered `SchemaStep` subclass declares its own input/output schema (tied to its DTOs). The loader looks up the step's schema from the registry to validate the definition's mapping at load (§6). A **branching step's output schema SHOULD declare its routing field as an enum**, which enables load-time branch-exhaustiveness checking (§6).

## 5. Loader mapping (format → WorkflowDefinition)

The custom loader constructs a `WorkflowDefinition` programmatically — **no `WorkflowCore.DSL`, no dynamic-LINQ** for the new format:
- Resolve `stepType` → `SchemaStep` subclass via the step-type registry.
- Build each `WorkflowStep`; carry `inputPath`/`outputPath`/`outcomeFrom` to the step instance via **direct setter-delegate Inputs** (`(step, data) => step.InputPath = "$.order"`) — the fluent-builder mechanism, read from plain JSON values, no string-expression parsing, no quotes.
- Resolve the workflow's `inputLanguage` from the binder registry and make it available to each step for its read expressions (the step's `Binder`/language is set from the workflow-level value); `outputPath` writes are always JSONPath regardless.
- Branching: build `WorkflowStep.Outcomes` as `IStepOutcome`s with **constant match-value delegates** (`_ => "approve"`) and the resolved next-step id. `default` becomes an outcome that matches the fallback. `next` becomes a single unconditional outcome. Routing itself is workflow-core's native `Outcomes`/`OutcomeValue` matching — the engine does it, the loader only populates it.
- Outcome production: the `SchemaStep` base, after `Execute` + write-output, evaluates `outcomeFrom` via the binder over the (post-output) data and returns `ExecutionResult.Outcome(value)`; absent `outcomeFrom`/branching → `ExecutionResult.Next()`.
- `onError` → set `WorkflowStep.ErrorBehavior`/`RetryInterval`/compensation.

## 6. Load-time validation
At definition load, fail with a diagnostic (naming the workflow/step) if:
- any `stepType` is not registered;
- any `next`/`outcomes` value/`default` targets a step id that does not exist;
- a step's declared input/output schema (from the registry) is incompatible with its `inputPath`/`outputPath` mapping;
- **branch exhaustiveness:** when a branching step's output schema declares its routing field as an enum, every `outcomes` key must be a valid enum value, and every enum value should be handled (or a `default` present). This is the payoff of step-owned schemas + declarative routing — `switch`-style exhaustiveness without routing in code.

## 7. Runtime policy — unmatched outcome
If `outcomeFrom` yields a value in no `outcomes` key: route to `default` if present; otherwise **fail-fast** — error the workflow instance with a diagnostic naming the step and the unmatched value. Never a silent stall (workflow-core's default no-match behavior is to stop with no next step, which is a silent-2am-page failure mode).

## 8. Dependency / CVE
Add a transitive override in the consuming project: `System.Linq.Dynamic.Core` 1.6.0 (fixes CVE-2024-51417; affected `< 1.6.0`). `WorkflowCore.DSL` 3.14.0 continues to run against it (a 1.3.0→1.6.0 minor bump — the loader spike confirms compatibility rather than assuming it).

## 9. Unproven mechanics the loader spike must prove
1. **Branching from JSON** — the json-loader spike proved *leaf `NextStepId` chains only*; branching (`outcomes`/`outcomeFrom` → `ExecutionResult.Outcome` → native `Outcomes` routing, built programmatically) is unverified, and this is where the `Step.Id + 1`/composite hazards live.
2. **Delegate-Input carrying** of `inputPath`/`outputPath`/`outcomeFrom` to freshly-instantiated step bodies per execution, without dynamic-LINQ.
3. **`WorkflowCore.DSL` 3.14.0 + `System.Linq.Dynamic.Core` 1.6.0** compatibility (the override doesn't break the DSL, which coexists in v1).
4. **`onError` behaviors** (retry/suspend/compensate/terminate) applied via `WorkflowStep` properties from JSON.
5. **`maxRetries` enforcement** — confirm Workflow-Core 3.14.0's native `Retry` does not auto-cap; enforce the cap via `ExecutionPointer.RetryCount` and escalate to `onExhausted` when reached.

## 10. Expression model (the forward-looking commitment)
JSONPath/JMESPath is *the* expression language, via the binder registry. This is committed because it must carry into the Phase-2 control-structure conditions (JMESPath supplies the boolean predicates `If`/`While` need and the projections/collections `ForEach` needs), so the DSL can eventually be dropped for one consistent expression model. v1 does not implement control structures; it only refrains from architecting them out.
