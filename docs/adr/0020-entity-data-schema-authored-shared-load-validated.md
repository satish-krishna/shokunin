# 20. The entity data shape is an authored JSON Schema in the definition, shared by guards and steps, validated at load and on write

Status: proposed

## Context

The statechart entity carries domain data — a feature has `riskLevel` and `prdRef`, a policy has `jurisdiction` and an expiry. Guards read into it (`when: data.riskLevel == 'high'`, ADR-0017) and activity workflow steps bind their inputs and outputs from it by path. ADR-0018 left that data a free-form `JObject`, which leaves two things unguarded: a guard or a step binding can reference a field that does not exist — a typo (`data.riskLevl`) or drift — and surface only as a silent misroute in production, and an activity can write a malformed value that quietly corrupts the record.

The obvious fix in this engine is a DTO: schemas here are DTO-derived (ADR-0003, ADR-0004), so a `FeatureData` DTO would give a schema for free. But a per-domain DTO is *code*, and a new domain that needs new code breaks the load-bearing bar of ADR-0015 — a new domain must be data. So the entity data shape cannot be a per-domain DTO; it has to be authored as data.

## Decision

**Each statechart definition carries a `dataSchema` — an authored JSON Schema for the entity's `data`, one per `entityType`, versioned with the definition.** It is the domain's shared data contract, referenced by both sides of the runtime: guards and activity-step path bindings on one side, entity data on the other.

It bites in two places, at the level chosen during design (option 2, open):

- **At load: path validation.** Every guard's JMESPath path and every activity step's entity-data binding is checked against the `dataSchema` when the definition loads. A path referencing a field absent from the schema fails fast at `Load()` — closing the silent-misroute class the same way the loader already fast-fails other malformed shapes (ADR-0010, ADR-0014), rather than discovering the typo as a wrong branch weeks later.
- **On write: data validation.** Entity `data` is validated against the `dataSchema` on every write through the sequenced path (ADR-0018), so an activity cannot silently persist a value that violates a declared field's type. Validation is **open, not strict**: declared fields are type-checked, undeclared fields are allowed through, so a domain can carry incidental data without exhaustively declaring it. Strict/closed rejection of unknown fields is a later tightening if a domain ever needs it.

**This is authored declarative typing, not the datamodel ADR-0016 rejected.** ADR-0016 rejected SCXML's *executable ECMAScript datamodel* — logic in the definition. A JSON Schema is pure shape, bounded and standard (the same character as JMESPath), and is exactly the typed-context idea XState carries; it reintroduces none of the executable content that was refused.

**Relationship to DTO-derived step schemas.** The engine's step bodies still derive their own I/O schemas from DTOs (ADR-0003, ADR-0005); nothing about that changes. The `dataSchema` is the authority for the entity `data` *document*; a step body's DTO describes only that step's local input/output *slice*; and the binding between a step and entity data is what the loader validates against the `dataSchema`. Two schema sources, a defined boundary — the entity schema owns the shared document, the DTO owns the step slice — so they compose rather than compete and cannot silently diverge on the fields a step reads or writes.

## Consequences

Typos and drift in guards and step bindings are caught at load, and malformed writes are caught before they persist, without either costing a per-domain DTO — so the "new domain is data" bar holds with real safety behind it. The cost is a JSON Schema validation on each entity write (a single small document, bounded) and a new authored-artifact type in the ecosystem alongside DTO-derived step schemas; the drift boundary above is what keeps that second schema source honest. The open (not strict) choice trades exhaustive-contract guarantees for author ergonomics, deliberately, and can be tightened per domain later. Choosing the JSON Schema validator is an implementation-plan decision; it must be a permissively licensed one (the common Newtonsoft.Json.Schema is request-limited above a free tier — a footgun to avoid, not adopt by reflex).

## Enforcement (planned)

A guard or step binding whose path is absent from the `dataSchema` fails at `Load()`, not at runtime. An activity that writes a value violating a declared field's type is rejected on write and never persisted, while an additive undeclared field is allowed through unchanged. A second domain declares its `dataSchema` as data, with no new code, and its guards and activity bindings validate against it through the same loader.
