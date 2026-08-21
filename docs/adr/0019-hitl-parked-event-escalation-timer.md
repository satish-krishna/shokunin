# 19. Human-in-the-loop is a parked event plus an escalation timer; no task-management subsystem

Status: proposed

## Context

Transitions in the statechart (ADR-0015) span a wide range: a fully automated build, a human approving a PRD, a human decision that must happen inside a deadline or escalate. Heavyweight business-process suites answer the human case with a task-management product — worklists, assignment, delegation, escalation chains, claim and unclaim, reminders, task forms. That is a large subsystem, and almost none of it is asked for. The trap is letting "a human decides here" pull an entire product into a runtime whose actual job is the state machine.

## Decision

**A human-gated state parks on an external event delivered through the intake edge; its status is `waiting-on-human`.** This is the same durable park the engine already has (`EventWaitStep`, ADR-0014) — the human's decision is just another external event arriving through intake, indistinguishable in mechanism from an automated activity publishing its outcome. HITL and no-HITL therefore share one execution model and differ only in who publishes the event: a person, or the activity workflow finishing (ADR-0015).

**A state may carry a deadline that races the decision.** The `deadline: { after, emit }` schedules a durable timer that, on expiry, emits a timeout event the machine routes on like any other — decide, or the clock decides for you. This escalation timer is the one net-new engine primitive the slice introduces: it composes the existing durable `delay` (ADR-0012) with the existing external-event wait (ADR-0014) into a timeout-races-event shape that neither does alone. It also closes, with a general primitive, the named no-deadline gap the kata spine deferred (ADR-0014) — rather than a kata-specific patch, a reusable race any state can declare.

**Everything about *who* is plain entity data, not a subsystem.** Assignee, worklist membership, and reassignment are ordinary fields and ordinary events, written through the serialized path and queried from the store (ADR-0018). Reassignment changes who owns the work without moving the state, which is the proof it is data and not a transition. No worklist engine, no assignment protocol, and no notification service is built for this slice; a downstream consumer of the event stream can send reminders without the runtime owning that concern.

## Consequences

One mechanism covers the automated, the manual, and the deadline-bounded transition, so there is no second code path for "manual" work to drift out of sync. The deadline primitive is reusable well beyond HITL — any activity that can hang gets a bounded wait — and it retires the kata spine's manual-termination-only failure mode. The cost of the thin choice is that nothing here offers a worklist UI, escalation hierarchy, or claim semantics; those are deliberately out of scope. A group-claim model with contention, if it is ever genuinely needed, is a real feature that reuses the per-entity lock (ADR-0018) and is deferred under YAGNI rather than anticipated.

## Enforcement (planned)

A parked human-gated state resumes on its external decision event and records the actor in the transition log. The same state under a deadline emits its timeout event and transitions when no decision arrives in time. The timer and the decision event racing together produce a single deterministic winner — never a double transition — asserted against real persistence the way the kata spine's publish-before-subscribe race already is (ADR-0014).

## 2026-08-21 note: the epoch gate lives in the dispatcher, not inside the timer

Plan 2 built this decision's escalation timer as literally `delay -> publishEvent` (`EscalationTimerWorkflow`, `engine/src/Shokunin.Statecharts/Durable/EscalationTimerWorkflow.cs`) composed from the existing durable `delay` primitive (ADR-0012) and Task 3's generic `PublishEventStep` — exactly as this ADR's Decision predicted, and it stays fully domain-agnostic: neither the timer workflow nor `PublishEventStep` reads an entity or a `seq`, only the `JObject` Data it was seeded with (`after`, `entityId`, `timeoutPayload`).

The open question this ADR left implicit — what stops a stale timeout (armed against a state the entity has since moved past) from double-applying — is answered by a *dispatcher-side* epoch gate, not a check inside the timer or inside `ApplyTransitionStep`'s write. `EnterStateStep` stamps the entity's post-write `seq` into the timer's seeded payload as `armedSeq` when it arms the timer (alongside a second, entity-aware `EscalationBridgeWorkflow` that parks on the timer's fire and turns it into a `Dispatch` call). On fire, `EscalationDispatchStep` — the *only* entity-aware step in the whole composition — reads `armedSeq` back out and passes it through as `StateEvent.ArmedSeq`. `StatechartDispatcher.Dispatch` (`engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs`) is the gate's single home: if `ArmedSeq` is set, it loads the entity's *current* `seq` through a fresh DI scope and silently drops the event — no `TransitionWorkflow` started, no state change, no log entry — the instant the two no longer match. A normal event (no `ArmedSeq`) is never gated.

This keeps the split this ADR called for exactly as sharp as it needs to be: the timer primitive (`delay -> publishEvent`) is reusable by any future feature that needs a durable "fire unless something else happens first" race, with zero statechart knowledge baked in, while the ONE place that knows what "stale" means for an entity — its `seq` — is the dispatcher, alongside the other statechart-aware orchestration it already owns. `ApplyTransitionStep` deliberately does not re-check `ArmedSeq` at all; its own `seq`-fenced `SaveWithLog` is only the concurrency backstop for a genuine write race, a separate concern from the epoch gate's "should this even be attempted" check. See ADR-0022 for the full accounting of the dispatcher and the durable-transition shape this composes with.
