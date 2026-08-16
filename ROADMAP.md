# Switchyard Roadmap

The engine library's forward view — what is built, what is committed to follow, and what belongs to the service phase. The load-bearing *decisions* live in `docs/adr/`; this file is the *sequence* and the intent behind it.

## Where v1 stands

`Switchyard.Workflows` v1 is shipped: a schema-driven orchestration engine on unmodified workflow-core 3.14.0 (no fork). A custom JSON-to-`WorkflowDefinition` loader replaces `WorkflowCore.DSL`; workflow data is a Newtonsoft `JObject`; steps bind typed DTOs over it via JSONPath/JMESPath; branching, error handling with engine-enforced `maxRetries`, load-time validation, and a runtime unmatched-outcome fail-fast are all in. See `NOTES.md` for what it does and how a host wires it.

## The library / service split (ADR-0001)

This repo is the **engine library**. The deployable **`Switchyard` service** — dotnet-jig-templated, carrying the UI and the full orchestration product, consuming this library as its Workflows module — is the **next phase and does not exist yet**. Anything hosting-, UI-, or cluster-shaped belongs to that service, not here.

## Committed follow-ons (not in v1)

Roughly in priority order:

1. **Control structures on the binding model → then delete `WorkflowCore.DSL`.** The *branching* control structures — `foreach`, `if`, `while`, `parallel` — are **built and merged** (each an `IStepShapeStrategy` on an unmodified stock workflow-core primitive; decisions in ADR-0010/0011). What remains of this arc, and it is the point of the arc:
   - **Timer primitives** (`delay` / `schedule` / `recur`) — not yet built. These add a *durable-timer* path the branching ports never exercise: the instance parks in the store and a background worker wakes it after an interval. That needs its own behavioral proof on Mongo (fired *after* the interval; `recur` *stopped* when its condition flipped) — the branching ports' green does not cover it, and in-memory timers differ from Mongo-persisted ones across process restart.
   - **Delete `WorkflowCore.DSL`** — the whole payoff. The DSL still coexists only because it owns these timer constructs; it cannot retire until the timers land (or are consciously dropped) and the two `SelectNextStep` forms are confirmed unused. Treat the timers and the deletion as one closing move, not two.
2. **Multi-step saga / compensation blocks.** v1 supports a single `compensateWith` step only.
3. **Full path-vs-schema compatibility validation.** v1 checks `outputPath` syntax only; `inputPath` is unchecked (no tractable path-into-schema API found yet).
4. **Numeric-enum routing.** v1 requires string-serialized routing enums (`StringEnumConverter`) and rejects numeric ones at load.

## The service phase

When service #1 begins: scaffold `Switchyard` from dotnet-jig, consume this library, and add the monitoring UI (jig / Angular, reading workflow-core's Mongo — poll, do not stream, for v1). The **distributed lock** — fenced + renewing, for cluster-mode HPA safety — belongs to the service, never the engine; it exists as a throwaway spike (`workflow-lock-spike`) and a written plan (`2026-08-14-fenced-renewing-workflow-lock.md` in the planning repo), with the real build parked. Working discipline for that phase (carried from the chassis work): build service #1 by hand, do not build template parameterization until service #2, stand up the failure-injection harness first, and remember the toy "call-an-API-and-write-a-record" workflow validates plumbing but does not count as one of the three real services.

## Honest caveats

- **Test-proven, not workload-proven.** The only consumer today is the test suite. The binding model — read-slice → typed step → write-slice → branch-on-enum — is an assumption the first real service will stress. Expect to learn where it bends then.
- **Persistence is verified only on Mongo and in-memory.** The `JObject` Bson serializer is Mongo-specific and quarantined to `Persistence/`. Any other provider (SQL/EF, etc.) needs its own `Data`-serialization hook and is unverified — a contained add, not a rewrite.
