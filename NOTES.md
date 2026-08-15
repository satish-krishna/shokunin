# Switchyard.Workflows — v1 Loader Notes

Switchyard.Workflows is a schema-driven orchestration engine library built on **unmodified workflow-core 3.14.0** (no fork — every customization goes through public extension points). It replaces `WorkflowCore.DSL` with a custom JSON-to-`WorkflowDefinition` loader in which the workflow data is a Newtonsoft `JObject` and every step binds typed DTOs over it through declared JSON schemas and path expressions.

The load-bearing decisions are recorded as ADRs in `docs/adr/` (0000-0009); the format is specified in `docs/superpowers/specs/2026-08-15-schema-binding-definition-format-design.md`.

## What v1 proves (all on unmodified workflow-core, no fork)

- **JObject-as-Data** persisted through the stock Mongo provider via a serializer **scoped to `WorkflowInstance.Data` only** — no process-wide blast radius (ADR-0003, ADR-0006).
- **Custom JSON loader** — no DSL, no dynamic-LINQ, no quoted-string inputs — building `WorkflowDefinition` programmatically with constant-expression `Inputs` (ADR-0004; Task 6).
- **Routing** — leaf (linear `next`) and branching (`outcomes` / `outcomeFrom` / `default`) via workflow-core's native `Outcomes`: `ValueOutcome` per key plus an `ExpressionOutcome` fallback for `default` (ADR-0007; Tasks 6-7).
- **Path binding** — JSONPath / JMESPath through a DI binder registry, workflow-level `inputLanguage` (default jsonpath), **no LINQ binder**; the JMESPath binder is stateless (ADR-0005; Task 4).
- **Step-owned schemas** — input/output JSON schemas derived from each step's `TInput`/`TOutput` DTOs via NJsonSchema (MIT), enabling enum-based branch-exhaustiveness (Task 9a).
- **Validation and safety** — load-time structural checks + enum-exhaustiveness + numeric-enum rejection, and a runtime unmatched-outcome **fail-fast** (a synthetic guard step terminates the instance rather than letting it silently stall) — spec §6/§7 (Task 9b).
- **Error handling** — native `onError` (retry / suspend / terminate / compensate) plus engine-enforced `maxRetries` (native retry is uncapped) via a host-attached `OnStepError` enforcer (ADR-0008, ADR-0009; Task 8).
- **CVE-2024-51417** neutralized by an explicit `System.Linq.Dynamic.Core` 1.6.0 override; the coexisting DSL confirmed to run under it (ADR-0004; Task 1).

## Host integration — what a consuming host MUST register and wire

The library ships mechanisms; the host owns hosting (ADR-0001). A consuming host must:

- Register DI singletons: `IStepTypeRegistry` (logical name to step `Type`), `IBinderRegistry` (jsonpath / jmespath), `IStepSchemaProvider`, and `IStepErrorPolicyStore`.
- Register each concrete `SchemaStep` subtype (transient) so workflow-core's `ConstructBody` DI-injects its `IBinderRegistry` — a step body with no parameterless constructor will silently never construct (and the workflow silently never completes) if its type is not registered.
- Construct `SwitchyardDefinitionLoader` with `(IStepTypeRegistry, IStepErrorPolicyStore, IStepSchemaProvider)` — and the `IStepErrorPolicyStore` passed here MUST be the same instance registered in DI (see Known Issues).
- Call `ScopedWorkflowDataSerialization.EnsureRegistered()` before the first persist (Mongo async mode).
- For `maxRetries` enforcement, attach the enforcer: `host.OnStepError += stepErrorPolicyEnforcer.Handle;` — the library ships no `AddSwitchyardWorkflow`/`UseSwitchyardErrorHandling` wrapper by design.
- Add `System.Linq.Dynamic.Core` 1.6.0 as an explicit `PackageReference` in the consuming project (the CVE override).

## Coexist-separate bridge

`WorkflowCore.DSL` remains present (running under the 1.6.0 override) as a bridge until the custom loader fully supersedes it. The v1 custom format covers leaf routing, branching, and error handling; it does not yet cover control structures — those still belong to the DSL for now.

## Committed follow-ons (not in v1)

- **Control structures** (if / while / foreach / parallel) reimplemented on the JSONPath/JMESPath binding model, then drop the DSL entirely — one expression model. Keeping the DSL for control flow would drag its separate dynamic-LINQ binder back in, which is exactly the awkwardness this engine removes.
- **Saga / compensation blocks** (multi-step) — v1 supports a single `compensateWith` step only.
- **Full path-vs-schema compatibility** — v1 validates `outputPath` syntax only and does not validate `inputPath` at all (no tractable path-into-schema API yet); the check is partial and documented as such.
- **Numeric-enum routing** — v1 requires string-serialized routing enums (`StringEnumConverter`) and rejects numeric-serialized routing enums at load; reconciling numeric enums is deferred.

## Known issues (pre-merge)

- **EphemeralMongo test-concurrency flake** — the two Mongo-backed test projects each start their own `mongod`; under a full-solution parallel `dotnet test`, Mongo-backed workflow tests intermittently time out. Everything passes per-project and in isolation. This needs a dedicated test-infra fix (serialize the Mongo projects / share one fixture / disable cross-collection parallelism) before the suite is relied on as a CI gate.
- **Policy-store instance-identity footgun** — if the `IStepErrorPolicyStore` the loader writes to and the one the enforcer reads from are different instances, `maxRetries` silently does not enforce and retries fall back to native-uncapped, with no error. The host composition must guard that they are the same singleton.
- **Triplicated simple-location-path parser** — the same simple-JSONPath-location grammar is hand-copied byte-for-byte in `SchemaStep`, `StepSchema`, and `SwitchyardDefinitionLoader`. Consistent today, but nothing enforces it; extract to one shared helper.
