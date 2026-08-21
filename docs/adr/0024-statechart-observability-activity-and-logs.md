# 24. Statechart observability: BCL `Activity` plus `ILogger`, one trace per dispatch, trace context never persisted

Status: accepted

## Context

The statechart runtime emitted no telemetry of its own. workflow-core carries its own `Activity` instrumentation for step execution, but the statechart layer that rides on top of it — the dispatcher, the transition steps, the in-memory runtime — was silent, and silent in exactly the places that hurt most: the epoch-gate drop in `StatechartDispatcher.Dispatch` (a stale escalation timeout that never escalated) returns with no signal anywhere; an event that matches no transition (`ApplyTransitionStep`'s and `StatechartRuntime.Drain`'s "unhandled" path) vanishes with no trace ("the button did nothing"); and per-entity lock contention is invisible until it is a timeout. A durable workflow you cannot see into mid-flight is the worst kind of system to operate.

`OpenTelemetry.Api` appears in the build only as a transitive dependency (workflow-core drags in `1.1.0`); no `.csproj` references it directly, and no `ActivitySource` existed anywhere in the statechart code before this decision. So there was no existing convention to extend — this ADR establishes one, in a vacuum, for the engine and the eventual service to share.

The hard question the design turned on: what does a span *mean* in a durable state machine, where a transition can park waiting for an event and resume hours later, possibly in a different process? `Activity.Current` is process-and-slice-local; the parent chain does not survive a park. Getting this wrong produces traces that look like observability and lie — a span held open across a six-hour park whose "duration" is wall-clock idle time, or a parent chain that silently snaps at the park boundary.

## Decision

**Emit through the in-box `System.Diagnostics.ActivitySource` only — never an OpenTelemetry or exporter type — so the library stays exporter-agnostic.** `StatechartDiagnostics` (`engine/src/Shokunin.Statecharts/Diagnostics/StatechartDiagnostics.cs`) owns one `ActivitySource` named `"Shokunin.Statecharts"`. The library produces `Activity` objects and structured `ILogger` records; a host decides what collects them (`AddSource("Shokunin.Statecharts")` on its own tracer provider, its own log exporter). When no listener is attached, `StartActivity` returns null and every `activity?.SetTag(...)` is a cheap no-op, so an un-instrumented host pays effectively nothing.

**One trace per `Dispatch` call — slice-per-trace, correlated by tag — and trace context is NEVER persisted across a park/resume.** Everything synchronous under a dispatch nests naturally into one span tree: lock acquire, the epoch gate, the transition write, guard evaluation, and the activity/timer *launch*. The moment work goes on the background host queue (the launched activity runs, the escalation timer counts down), that is a *future* dispatch, and therefore a *future* trace. When an escalation timer fires hours later, `EscalationDispatchStep` calls back through `Dispatch` with the timeout event, which starts its own root span — a new trace stitched to the entity only by the `statechart.entity_id` tag, never by persisted trace context. No `traceparent` is ever written into workflow data or entity state. Precise about the parent: the runtime does not *force* that later span to be a root — `StartActivity` parents to whatever `Activity.Current` happens to be at the call site, and because the off-stack callback runs via `Task.Run` (which captures `ExecutionContext`) and inside a workflow-core step (which carries its own instrumentation), the fire's dispatch span may legitimately nest under an ambient host or workflow-core span rather than root cleanly. That is fine and often desirable (a Plan 4 HTTP-intake dispatch nesting under its request span is exactly right); what the design guarantees is the *negative* — no statechart trace context is persisted and restored to artificially re-link across the park — not that every resumed dispatch is a detached root. This was a deliberate fork away from a single span-tree-per-instance model (which would have required persisting and restoring W3C trace context on every park); slice-per-trace keeps trace context out of the persistence layer entirely, at the cost of making the correlation tags load-bearing (see Consequences).

**The model rests on one proven assumption: `Activity.Current` flows across the sync-runner boundary.** `StatechartDispatcher.Dispatch` starts the `statechart.dispatch` span and then runs the transition via `ISyncWorkflowRunner.RunWorkflowSync`; the from-state, to-state, guard, and outcome are known only *inside* `ApplyTransitionStep`, which stamps them onto `Activity.Current`. That only works if the ambient `Activity` (an `AsyncLocal`, riding `ExecutionContext`) survives into the step the runner executes. This was front-loaded as a risk gate and proven on real Postgres (`ActivityContextFlowProbeTests`) before any other instrumentation was written — if it had come back false, the design would have threaded an explicit span context through `StateEventInput` instead.

**A frozen tag/scope vocabulary, shared verbatim by spans and log scopes.** All keys carry the `statechart.` prefix: `entity_type`, `entity_id`, `state`, `from_state`, `to_state`, `event_type`, `event_by`, `guard`, `status`, `outcome`, `seq`, `armed_seq`, `correlation_key`. The dispatcher opens an `ILogger.BeginScope` with the same identifier keys, so a console log and a backend span speak one vocabulary. The `outcome` tag is a closed set — `transitioned`, `dropped_stale`, `dropped_unhandled`, `error` — and is the mechanism that makes the silent paths queryable.

**Both channels, not one: traces AND structured logs at every silent-drop point.** A span tag `outcome=dropped_stale` is invisible unless someone is actively querying a trace backend for it; the machine must also be watchable at a console during review and debugging. So each vanishing point emits both: the epoch-gate drop sets `dropped_stale` on the span *and* logs a `Warning` with the armed/current `seq`; an unhandled event sets `dropped_unhandled` *and* logs an `Information` naming the event and state; a committed transition logs an `Information` with the from/to hop.

**The `error` outcome is set by the dispatcher, from the returned instance — not by a try/catch around a rethrow.** A transition step (`ApplyTransitionStep`, `EnterStateStep`) runs with `ErrorBehavior=Terminate` (ADR-0022's ADR-0009 discipline), so a thrown step does NOT surface as an exception out of `RunWorkflowSync` — it terminates the instance and the call *returns* a `Terminated` `WorkflowInstance`. `StatechartDispatcher.Dispatch` therefore inspects the returned status: `Terminated` sets `outcome=error`, `Activity.SetStatus(Error)`, and a `Warning` (the entity was not advanced by this event), and does NOT rethrow — a race-loser terminating cleanly for a caller to re-dispatch is the established ADR-0022 contract, and this only makes it visible. The one path that *does* throw out of `RunWorkflowSync` (a sync-run timeout) is caught, marked `error`, logged at `Error`, and rethrown, since that is a real infrastructure failure the caller must see. The verdict tags are ordered to never lie: `ApplyTransitionStep` stamps the from/to/status *attempt* before the write but the `transitioned` *verdict* only after `SaveWithLog` commits, so a write that throws (a `ConcurrencyException`, a `DataValidationException`) leaves no `transitioned` tag for the dispatcher's `error` to contradict.

**Span shapes.** `statechart.dispatch` is the only root span (one per inbound event). `statechart.escalation.arm` and `statechart.escalation.cancel` are child spans that nest under a dispatch span, because arming (in `EnterStateStep`) and cancel-on-exit (in `EscalationCancellation`, via `ApplyTransitionStep`) both run inside a dispatch slice and both wrap real I/O whose latency is worth seeing. "Fire" gets no span of its own by design: a timer's fire is just another `Dispatch` of the timeout event, already fully traced — a stale fire surfaces as the `dropped_stale` dispatch span, a live fire as a `transitioned` one.

```mermaid
sequenceDiagram
    participant C as Caller
    participant D as Dispatch (slice 1)
    participant Q as Host queue
    participant T as Timer fires (slice 2)
    C->>D: event
    Note over D: trace A — statechart.dispatch<br/>tags: entity_id, from/to, outcome=transitioned<br/>child: escalation.arm
    D->>Q: StartWorkflow(timer) — off-stack
    Note over D: trace A ends (sub-second)
    Q-->>T: deadline elapses (hours later)
    T->>D: Dispatch(timeout event)
    Note over T,D: trace B — a NEW statechart.dispatch<br/>correlated to trace A by entity_id tag, never persisted context<br/>(may nest under an ambient host span)<br/>outcome=transitioned OR dropped_stale
```

**Both runtimes emit the same vocabulary.** The in-memory `StatechartRuntime` (Plan 1) instruments its `Drain` loop with the identical `statechart.dispatch` span and the identical logs, so a host swapping runtimes sees one observability surface. Because `StatechartRuntime` is hand-constructed (not DI-resolved) in six places, its `ILogger` parameter is optional and defaults to `NullLogger`, so those call sites and any embedding host that predates telemetry keep compiling and running unchanged.

## Consequences

The three silent failures are now loud in both channels. A deadline that never escalated, an event that matched nothing, a transition that committed — each is a queryable span outcome and a console log line. This is the whole point: the runtime is observable at exactly the seams where it used to go quiet.

Correlation is now load-bearing, and that is the tax of slice-per-trace. There is no parent chain holding a trace together across a park — the `statechart.entity_id` tag *is* the thread. A missing, misspelled, or inconsistently-named identifier tag does not degrade a trace; it produces confetti. Freezing the tag keys once, in `StatechartDiagnostics`, and having every component emit them verbatim, is therefore not tidiness — it is the correctness condition for the whole approach, and it is why the keys live in one place as constants rather than as string literals at each call site.

Trace context never enters persisted state. The persistence-provider rework (ADR-0021) and the durable transition's crash-recovery guarantees (ADR-0022) are untouched by this decision — there is no `traceparent` column, no trace context in `WorkflowInstance.Data`, nothing to serialize or restore. This was the deciding advantage of slice-per-trace over a persisted span tree.

The costs: `ILogger` is now threaded into `StatechartDispatcher`, `ApplyTransitionStep`, and `EnterStateStep` (all DI-constructed, so transparently injected) and optionally into `StatechartRuntime`; and a new tag schema now exists that the engine, the statechart layer, and the eventual service must all emit consistently or the cross-component traces fragment. That shared-contract risk is exactly why this is an ADR and not an inline convention.

What this does NOT do: it does not configure any exporter, sampler, or backend — that is the host's job, and deliberately so. A library that phones home to its own tracer is a library nobody wants in their process.

## Enforced by

The gates assert observable telemetry — captured `Activity` spans and captured `ILogger` records — never internal counters, per the repo's standing discipline.

`ActivityContextFlowProbeTests` (`engine/tests/Shokunin.Statecharts.Durable.Tests/ActivityContextFlowProbeTests.cs`) is the front-loaded risk gate proven before any other instrumentation: an ambient `Activity` started before `RunWorkflowSync` is still `Activity.Current` inside `ApplyTransitionStep`, so a tag the step sets lands on it — the assumption the whole one-trace-per-dispatch model rests on.

`DispatchTelemetryTests` (`engine/tests/Shokunin.Statecharts.Durable.Tests/DispatchTelemetryTests.cs`) proves the durable dispatch span: a stale event yields one `statechart.dispatch` span tagged `dropped_stale` with the identity tags, a normal event yields one tagged `transitioned` with the full `from_state`/`to_state`/`status` detail, and a transition that terminates (dispatched at a non-existent entity, so `ApplyTransitionStep` throws and the instance terminates) yields one tagged `error` — proving the returned-`Terminated`-status path, not a rethrow, is what surfaces the failure. Its assertions filter captured spans by entity id (via `DispatchSpanFor`), not a bare `ContainSingle` on the operation name, so the process-global `ActivityListener` cannot be contaminated by a sibling test regardless of collection-parallelism settings.

`DispatchLoggingTests` (`engine/tests/Shokunin.Statecharts.Durable.Tests/DispatchLoggingTests.cs`) proves the "both channels" half against a `CapturingLoggerProvider`: the epoch-gate drop logs a `Warning`, an unhandled event logs its trail, and a committed transition logs its hop.

`EscalationTelemetryTests` (`engine/tests/Shokunin.Statecharts.Durable.Tests/EscalationTelemetryTests.cs`) walks a real deadline to prove arming emits a `statechart.escalation.arm` span plus a log, and that leaving the state before the deadline emits a `statechart.escalation.cancel` span plus a log.

`StatechartRuntimeTelemetryTests` (`engine/tests/Shokunin.Statecharts.Tests/StatechartRuntimeTelemetryTests.cs`) proves the in-memory runtime emits the same span vocabulary and the same logs (committed and `dropped_unhandled`) as the durable path — the parity guarantee. Its assertions filter captured spans by a globally-unique entity id, because `ActivityListener` is process-global and this project runs test classes in parallel; a bare `ContainSingle` on the operation name would be contaminated by sibling tests' spans.
