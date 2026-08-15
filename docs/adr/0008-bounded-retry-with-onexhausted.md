# 8. Bound step retries with maxRetries and a defined exhausted behavior

Status: accepted

## Context

Steps fail. workflow-core has native retry, but its default retry is effectively unbounded — a step that always fails retries forever, spinning against a dead dependency with no terminal state. For an orchestration engine that is not acceptable: a failure needs a ceiling and a defined thing that happens when the ceiling is hit.

## Decision

The v1 error model adds an engine-enforced `maxRetries` on top of workflow-core's retry interval, with an `onExhausted` behavior that defaults to suspending the workflow — surfacing it for intervention — rather than looping silently or failing outright. Step-level `onError` carries the behavior, the retry interval, the max-retry count, and an optional `compensateWith`.

## Consequences

A poison step stops after a bounded number of attempts and surfaces, instead of spinning forever. The cost is that the engine counts and caps retries itself — reading `ExecutionPointer.RetryCount` — rather than delegating entirely to workflow-core's native retry, because native retry alone will not enforce a ceiling.
