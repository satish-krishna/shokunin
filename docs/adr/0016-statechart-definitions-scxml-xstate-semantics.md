# 16. Model statechart definitions on SCXML and XState semantics, with our own JSON serialization

Status: proposed

## Context

The statechart layer (ADR-0015) needs a definition format: the data a domain author writes to describe states, transitions, guards, activities, and deadlines. Two failure modes bracket the choice. Inventing a format from scratch is arrogant — statecharts are a fifty-year-old idea with settled, subtle semantics (which transition wins when several match, how events are ordered, what fires when an activity completes), and a fresh format rediscovers those edge cases the hard way, in production. Adopting a full standard and its toolchain is the opposite mistake — most of the spec is weight we do not need, and some of it fights decisions already made here.

The candidates are real. **SCXML** is the W3C Recommendation for event-driven statecharts: states, transitions with `cond` guards, `onentry`, `<invoke>` for activities, done-events on activity completion, `<send delay>` for timed events — our model is a subset of it, formally specified. **XState** is the de-facto pragmatic JSON form of the same semantics (`on`, `guard`, `invoke`, `after`), and the schema sketched during design already landed on its shape. **BPMN 2.0** is what the phrase "BPM" evokes, but it is the wrong shape — it models control flow between tasks, not an entity resting in a state and reacting to events, and it fights the model ADR-0015 chose. **Amazon States Language** is a JSON "state machine" that is really a workflow DAG, which is the layer we build *above*, not the machine.

## Decision

**Align the semantics to SCXML; serialize as our own XState-shaped JSON.** The concept mapping is faithful: `<state>` → a `states` entry; `<invoke src>` → a state's `activity` (a workflow id); `<transition event cond target>` → an `on` entry with `when`/`to`; SCXML `cond` and XState `guard` → `when`, a JMESPath expression (ADR-0017); `<send delay>` plus its transition → a state `deadline` (ADR-0019); `<final>` → `terminal: true`; SCXML document-order transition selection → array order, first match wins. We own the wire format rather than adopting SCXML XML or aiming for spec compliance — exactly the call ADR-0004 already made when it replaced the DSL with a custom JSON loader to control the format; the statechart layer follows the same rule, and the definition validates from a DTO-derived JSON schema like every other Shokunin definition (ADR-0003).

**One deliberate divergence from SCXML: activities emit semantic outcome events, not generic done-events.** SCXML fires a generic `done.invoke.<id>` when an activity completes and expects the guard to dig through its payload; instead, an activity emits a named domain event — `build.succeeded`, `build.failed` — carrying its discriminator, so routing reads as domain language (`on: build.succeeded`) rather than `on: done.invoke.build` plus a guard reaching into `_event.data`. This matches how the kata launcher already publishes named outcomes (`kata.done` with a verdict, ADR-0014). Infrastructure failure — an activity that dies without emitting, by crash or exhausted retries — is caught by the transition workflow and surfaced as a synthetic `activity.failed` event plus `status: failed` (ADR-0018), so a dead activity can never silently wedge the entity.

We reject full SCXML: the XML syntax, parallel states, history states, the ECMAScript datamodel, and executable content. The flat slice (ADR-0015 defers hierarchy) needs none of it, and the ECMAScript datamodel in particular conflicts with binding via JMESPath over a `JObject` (ADR-0003, ADR-0005).

## Consequences

We inherit SCXML's documented hard semantics — transition selection, event ordering, done-on-complete — without carrying its weight, and the schema stays small enough to reason about and validate like the rest of the engine's definitions. The status enum is deliberately *not* part of the definition; it is a runtime projection (ADR-0018), so the authored artifact is pure structure. If interop with a BPM modeler is ever required, the semantic alignment makes an export adapter feasible; we do not build one now, because the slice does not need it and speculative interop is the tail wagging the dog.

## Enforcement (planned)

A definition round-trips through the DTOs unchanged. The feature lifecycle and a second, unrelated domain both load through the same loader and run on the same runtime. A state whose activity emits its named outcome event routes on that name, with no generic done-event anywhere in the path, and an activity that dies without emitting surfaces `activity.failed` and a `failed` status rather than leaving the entity parked forever.
