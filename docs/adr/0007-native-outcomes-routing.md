# 7. Route branches through workflow-core's native Outcomes

Status: accepted

## Context

Branching workflows route on a step's result. workflow-core has a native mechanism for this: `WorkflowStep.Outcomes`, a list of `ValueOutcome` pairing a match value with a next step. The open question — and the single riskiest unknown in the whole engine — was whether a custom loader could build that programmatically, without the DSL and without the fluent builder, and have it actually route. If it could not, the custom-loader approach itself was in doubt.

## Decision

Branching is built on workflow-core's native `Outcomes`, constructed programmatically by the loader. Steps do not declare their outcomes in code; the definition declares them (`outcomeFrom` plus outcomes) and the loader wires them. Task 2 proved this works through public API with no fork, and review re-decompiled 3.14.0 independently to confirm it.

Two decompiled traps the loader must honor, or routing breaks silently rather than loudly:

- `ExternalNextStepId` (the string next-step field) is not resolved at runtime — only the integer `NextStep` routes, in `ExecutionPointerFactory.BuildNextPointer`. Our JSON uses string step ids, so the loader must resolve every string id to an integer `NextStep` at build time.
- The entry step must have `Id == 0` — `BuildGenesisPointer` hardcodes StepId 0. The loader assigns it.

`ExpressionOutcome`, a sibling of `ValueOutcome` for non-constant match values, is unused in v1; revisit it only if dynamic match values arise.

## Consequences

We route on workflow-core's own tested mechanism instead of reinventing a dispatcher, and steps stay ignorant of their own routing — a step is reusable across definitions that branch on its result differently. The cost is that the loader carries the string-to-integer resolution and the `Id == 0` genesis rule as load-time invariants. Get either wrong and the failure mode is a silent wrong branch, not an exception — which is exactly why both are pinned by a falsifiable test.

## Enforced by

Task 2's routing test asserts the untaken branch did not run (not merely that the taken one did), so a broken resolution surfaces as a red test. Load-time validation checks branch exhaustiveness against the routing enum.
