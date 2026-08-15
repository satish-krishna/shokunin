# 9. Enforce maxRetries via a host-attached OnStepError subscriber

Status: accepted

## Context

ADR-0008 committed to a bounded retry (`maxRetries`) with an `onExhausted` behavior. But workflow-core's native `Retry` is uncapped — `RetryHandler` increments `RetryCount` and reschedules the step indefinitely, with no cap check anywhere — and a step body cannot suspend or terminate its own workflow: no `ExecutionResult` factory (`Next`/`Outcome`/`Persist`/`Branch`/`Sleep`/`WaitFor…`) reaches `WorkflowInstance.Status`. So the cap cannot be enforced from inside the step or the definition. It needs a seam in the host's error pipeline — which collides with ADR-0001, under which the engine library ships no hosting.

## Decision

The library ships the enforcement MECHANISM, host-agnostic; the host ATTACHES it. Two public components:

`IStepErrorPolicyStore` / `StepErrorPolicyStore` — a DI singleton keyed by `(workflowDefinitionId, version, stepId)` to `(maxRetries, onExhausted, compensationStepId)`. The loader populates it at `Load()` time, because native `WorkflowStep` has no field to carry a cap.

`StepErrorPolicyEnforcer` — a subscriber matching `IWorkflowHost.OnStepError`'s signature. On a step failure it looks up the policy, reads the failed pointer's `RetryCount`, and when the count exceeds `maxRetries` escalates per `onExhausted` by reusing the native `Suspend`/`Terminate` handlers (and replicating `CompensateHandler`'s behavior-independent pointer bookkeeping for compensate-on-exhaust, since that handler gates on `ErrorBehavior == Compensate`, which is `Retry` here).

The library never wires itself onto a host — no `AddSwitchyardWorkflow`, no `UseSwitchyardErrorHandling`. The consuming host, and the tests, do `host.OnStepError += enforcer.Handle`. This keeps ADR-0001 intact (the library ships the mechanism, the host owns attachment) while fulfilling ADR-0008 (maxRetries works, proven end-to-end on this branch).

`OnStepError` was chosen over an additional `IWorkflowErrorHandler` for `Retry` (which would depend on undocumented DI `IEnumerable` ordering to run after the native handler) and over a step middleware (which wraps execution, not the error pipeline, and still can't reach `Status`). `OnStepError` fires synchronously inside the executor's catch block — after native retry bookkeeping but before the persist — on the same `WorkflowInstance` reference the consumer persists and re-reads. An escalation that sets `workflow.Status` is captured by the very next persist and blocks re-entry, since the consumer only re-runs `Runnable` instances. Race-free by construction, not by luck.

## Consequences

`maxRetries` and `onExhausted` work without forking and without a step-body hack, and the enforcement stays out of the library's hosting-free core. The costs are real and worth naming:

The host must register the policy-store singleton AND attach the subscriber — new integration surface. If the instance the loader writes to and the instance the enforcer reads from differ, policies silently never enforce and retries fall back to native-uncapped, with no error. The service integration must guard that wiring.

The `RetryCount` semantics are a trap: native increments it on the initial attempt too, so the cap is `RetryCount <= maxRetries` (escalate only when it exceeds). The off-by-one shipped once as a fake-green — the tests asserted `RetryCount == maxRetries`, true under the bug — and was caught only by counting actual step-body executions.

Compensate-on-exhaust replicates only the flat-model bookkeeping (no resume-children-after-compensation continuation), which is sufficient for v1's no-loops / no-sub-workflow scope and no more.

## Enforced by

`ErrorHandlingTests` — the maxRetries tests count actual step-body executions (`== 1 + maxRetries`) via a DI `ExecutionCounter`, and fail under the off-by-one; suspend, terminate, and compensate-on-exhaust are each proven by a running workflow against Mongo.
