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
