# Schema-Driven Orchestration Platform — Architecture & Design Review

## 1. Purpose and scope

This document is an architecture overview of a schema-driven orchestration platform, written for a design review ahead of a second deployment. It describes what the platform is, the decisions that shape it, and — deliberately — the places where it is proven versus merely reasoned, because a reviewer needs the seams as much as the shape.

The platform is two reusable orchestration engines plus a deployable service that hosts them:

- **Workflows** — a schema-driven engine for finite, directed processes (a job that runs, branches, retries, and completes). Workflow data is a JSON document; each step binds typed inputs and outputs over it through declared path expressions and schemas.
- **Statecharts** — a sibling engine for long-lived business entities that move through a lifecycle over time (a feature, an issue, a case), driven by events, with human-in-the-loop steps, deadlines, and a durable audit trail.
- **The service** — a deployable modular monolith that consumes both engines as libraries and carries the HTTP surface, persistence wiring, and operational concerns.

Both engines are built on **unmodified [workflow-core](https://github.com/danielgerlag/workflow-core) 3.14.0** as the durable-execution substrate. That constraint is the single most important thing to understand about the design, so it comes first.

This deployment targets **MongoDB as its single persistence backend, running multi-pod.** The design is provider-agnostic behind contract-tested ports, so this document describes the platform generally where the architecture is backend-neutral and calls out MongoDB specifically wherever the choice or the multi-pod topology actually matters — most consequentially in the concurrency, startup, and maturity sections (§7, §10, §11).

## 2. Design tenets

Five tenets recur across every decision. A reviewer who holds these five in mind can predict most of the structural choices below.

### 2.1 Never fork the substrate

Every customization goes through workflow-core's public extension points: custom step bodies, programmatically built workflow definitions, scoped serializers, and a custom loader. If a capability cannot be reached through the public API, that is treated as a wall to surface and design around, not a fork to cut.

This is not dogma for its own sake. A fork means owning a durable-execution engine forever, re-merging upstream by hand, and losing the one property that made building on a mature engine worthwhile: that its crash-recovery, persistence, and scheduling are somebody else's tested problem. The invariant is what the rest of the design defends, and it has cost real work — synthetic step ids to route around a blocking primitive, a two-pointer split to buy crash-safety, and an `[Obsolete]` public query used deliberately because it is the only server-side-filtered instance lookup the public API exposes. Each of those is a wall designed around rather than cut through.

The alternatives were evaluated and rejected: a dedicated durable-execution server was judged to buy durability that short workflows do not need at the price of operating a server cluster; a general low-code engine was rejected because its execution and JSON models do not fit schema-over-document binding.

### 2.2 Eliminate silent failure

The recurring enemy in a durable-execution system is not the loud crash — it is the instance that stalls forever at "runnable" with no error, no page, and a green test suite. The platform treats silent failure as the primary defect class and attacks it three ways: **fail fast at load time** (an unconstructible step, an unknown binding language, a malformed definition all throw at `Load()`, not at the first execution hours later); **fail loud at runtime** (an unmatched branch or an exhausted retry terminates the instance rather than stalling it); and **make every silent-drop path observable** (a dropped stale event emits a trace tag and a structured log line, not nothing).

A direct corollary governs the test suite: safety-critical claims are asserted on **observable behavior** — persisted rows, log contents, workflow status — never on internal counters, because a counter-based assertion has shipped a fake-green here before.

### 2.3 Split the reusable engine from the deployable service

The engines are provider-agnostic and framework-agnostic libraries. The service owns hosting, HTTP, UI, and cluster concerns. Engine code may never depend on service code. This one boundary dictates a surprising number of downstream choices — where shared primitives live, why persistence is pushed out into adapters, and why the definition catalog needs two abstractions instead of one (see §8.3).

### 2.4 One store for all data

A deployment picks exactly one persistence backend, and everything lands on it: the substrate's own instance state, the statechart entity store, and every module's domain data. There is no configuration in which two of those use different stores, because a torn write across two stores is precisely the corruption the durability design exists to prevent. The provider is chosen at the composition root at build time — never auto-discovered, never a runtime switch.

### 2.5 Enforce architecture at compile time, not in review

Load-bearing structural rules are compile-time build errors (Roslyn analyzers, all non-suppressible), not conventions a reviewer has to remember. A rule that can be silently suppressed will eventually be silently suppressed; a rule whose config file can be deleted needs a guard on the file's own existence. §9 covers the eight rules and why each one is a gate rather than a guideline.

## 3. System decomposition

```mermaid
flowchart TB
    subgraph service["Deployable service (modular monolith)"]
        host["Host (composition root)"]
        web["Web / transport substrate"]
        modWf["Workflows module"]
        modDef["Definitions module (catalog)"]
        host --> web
        host --> modWf
        host --> modDef
    end

    subgraph engine["Reusable engine libraries (provider- and framework-agnostic)"]
        wf["Workflows engine<br/>(JSON loader + binding model)"]
        sc["Statecharts engine<br/>(entity runtime + durable transitions)"]
        lock["Locking port<br/>(per-entity distributed lock)"]
        persist["Persistence ports<br/>(entity store, contract-tested)"]
    end

    subgraph adapters["Persistence & lock adapters behind one port set (provider chosen at composition root)"]
        mongo["MongoDB — selected for this deployment"]
        others["Other adapters<br/>(contract-verified, not deployed here)"]
    end

    subgraph substrate["Durable-execution substrate"]
        wc["workflow-core 3.14.0 (unmodified,<br/>on the MongoDB persistence provider)"]
    end

    modWf --> wf
    modDef --> persist
    host --> sc
    host --> lock
    sc --> wf
    wf --> wc
    sc --> persist
    sc --> lock
    persist --> mongo
    persist -.-> others
    lock --> mongo
    wc --> mongo
```

The engine libraries know nothing about HTTP, hosting, or a specific database. The service selects one adapter family at startup and wires it through every port; for this deployment that is the MongoDB adapter, and the substrate's own instance state lands on the same MongoDB store (§2.4). The substrate sits underneath both engines and is never modified.

## 4. The Workflows engine

The Workflows engine replaces workflow-core's built-in DSL with a custom JSON-to-definition loader. A workflow is a JSON document; its runtime data is a live JSON object carried through the substrate; each step binds typed input and output DTOs over that document.

### 4.1 Data is a JSON document, addressed by path

Workflow data is carried as a Newtonsoft JSON object directly, never wrapped in a POCO, because wrapping breaks the substrate's own data serializer on the persistence round-trip. This gives uniform, schema-addressable data that survives persistence, at the cost of no compile-time typing of the carrier itself — typing lives at each step's edge, via the JSON schema that step declares.

Steps read and write the document through **path binders**: JSONPath or JMESPath, selected per workflow by an `inputLanguage` declaration that travels *in the definition* so a definition is portable and cannot silently misbehave on a host with a different default. Read expressions (`inputPath`, branch selectors) honor the declared language; writes are always JSONPath, because writing to a location is an addressing operation, not a query. There is deliberately no LINQ- or string-eval binder — that path carried a known CVE and does not fit JSON addressing.

### 4.2 Routing rides native primitives, with two decompiled traps honored

Branching is built on the substrate's own native outcome mechanism, constructed programmatically by the loader. This was the single riskiest unknown in the whole custom-loader approach and was proven by decompiling the substrate and re-verifying independently. Two traps, if not honored, break routing *silently* rather than loudly: a string next-step id is ignored at runtime (only the integer form routes), so the loader resolves all string ids to integers at build time; and the entry step must carry id zero. Both are pinned by tests that assert the *untaken* branch never ran.

### 4.3 Bounded retries and loud termination

The substrate's native retry is effectively uncapped. The engine adds an enforced retry cap with a defined exhausted-behavior (default: suspend the instance for intervention, never loop forever). Because a step body cannot reach the instance's status, and the engine may not host, the library ships the *mechanism* (a policy store populated at load time, plus an error-pipeline subscriber) and the host *attaches* it to the substrate's error event. An unmatched branch, an exhausted retry, and a non-boolean loop predicate all terminate the instance loudly rather than stalling it.

### 4.4 Control structures and timers on stock primitives

`foreach`, `if`, `while`, `parallel`, and the timer primitives (`delay`, `recur`, `schedule`) are each a thin strategy building a step over an *unmodified* stock primitive. The loader itself is a shape-agnostic orchestrator over a list of shape strategies, so adding a control structure is an insertion, not an edit to existing dispatch.

Body contracts differ deliberately by what can safely touch the shared document: parallel branches are read-only; `foreach` bodies are side-effect-only (a write would race under parallel fan-out); `if`/`while` bodies may write (a `while` body *must* write, or it never terminates). The `schedule` primitive is the one genuinely new shape — the stock primitive blocks when chained, so it is wired as a sibling fan-out for true fire-and-forget, which is why it is the only shape that emits two physical steps and needs a synthetic id.

### 4.5 A durable wait primitive for external work

A generic `waitFor` leaf lets a workflow durably launch external work, park on its result event, and branch on it — without holding a thread and without re-running the external work if the process crashes while parked. Crash-safety comes from splitting the launch and the wait into two execution pointers: the launch *completes* as its own pointer, so recovery after a crash-while-parked never re-launches. Every launcher code path ends in exactly one result-publish, so a parked workflow is always resumed. This same split-pointer pattern is the crash-safety foundation the Statecharts engine builds on directly (§5.3).

## 5. The Statecharts engine

The Statecharts engine is for long-lived entities that rest in a state and move on events over time. It is layered *on top of* the Workflows engine and the same substrate.

### 5.1 The entity is a row, not a long-lived instance

The core decision: **a statechart entity is a durable store row that is the single source of truth — not a long-lived workflow instance.** Each inbound event is applied by a short-lived transition workflow that reads the entity, evaluates a guard, writes the new state, launches the state's activity, and dies.

The rejected alternative — modeling the whole entity as one long-running instance — accumulates execution pointers without bound, pins every entity to the definition version it started under with no freedom to prune, and cannot clean up a still-live entity. Making the entity a row and each transition a mortal instance keeps definition-version freedom and bounded, disposable instances while inheriting the substrate's crash-recovery. A new statechart domain is therefore *data* (a definition), not new engine code.

Everything is an event. A human decision and an automated activity completion differ only in *who publishes the event* — they drive the identical transition path, so there is exactly one code path to reason about for "how does an event become a state change."

### 5.2 Definitions, guards, and validation

Definitions follow SCXML/XState semantics (states, guarded transitions, activities, done-on-complete, document-order first-match) but serialize as JSON the platform owns. One deliberate divergence: an activity emits a *named domain event* rather than a generic done-event.

Guards are pure JMESPath, evaluated first-match-wins over an ordered transition list. The rule that keeps guards from rotting into an accidental programming language: a guard has **no side effects and introduces no new information** — if a decision needs information not already present, that is an activity (real code) emitting an event, never a guard. JMESPath's read-only nature enforces that for free.

Entity data is validated against an authored schema on every write (open, not strict). The status enum (in-progress, waiting-on-human, and so on) is a *materialized projection* of state, never a second source of truth.

### 5.3 A transition is two pointers split at the write

```mermaid
sequenceDiagram
    participant Caller as Event source<br/>(human / activity / timer)
    participant Disp as Dispatcher
    participant Lock as Per-entity lock
    participant Apply as ApplyTransition (pointer 0)
    participant Store as Entity store
    participant Enter as EnterState (pointer 1)
    participant Act as Activity / deadline timer

    Caller->>Disp: Dispatch(event)
    Disp->>Lock: acquire(entityType:entityId)
    Disp->>Disp: epoch gate — load seq, compare armedSeq
    Note over Disp: stale timeout is dropped here<br/>(trace tag + log, no write)
    Disp->>Apply: run transition synchronously
    Apply->>Store: SaveWithLog (seq-fenced, one atomic commit)
    Note over Apply,Store: entity write + audit-log append<br/>land together or not at all
    Apply->>Enter: route (pointer 0 complete)
    Enter->>Act: launch activity, arm deadline timer
    Enter-->>Disp: complete
    Disp->>Lock: release (in finally)
```

A transition is two execution pointers, split at the write. The first loads the entity through a fresh scope, resolves the guarded transition, validates, and performs exactly one sequence-fenced write. The second — downstream of that committed write — launches the target state's activity and arms any deadline. Splitting them buys crash-safety for free: the substrate never re-runs a completed pointer, so a crash between the write and the launch re-runs only the second pointer on recovery and never re-applies the transition. This is the one genuinely subtle boundary in the design, and it was proven test-first against a real database — driving a host to the exact window between the two pointers, abandoning it, and asserting a fresh host recovers with no double-apply and no dropped launch — before anything was built on top of it. (That proof, and the concurrency proofs below, currently run against the relational backend rather than MongoDB — see §11, which treats this as the deployment's leading caveat.)

The entity write and its audit-log append are **one atomic commit** — on MongoDB, a multi-document session transaction wrapping the filtered entity replace and the log insert. There is no window where the state has advanced but the log has not, or vice versa. The fence is explicit in the write itself: the entity replace filters on the current sequence (`{ _id, seq }`), so a stale write matches no document and lands nothing — not a read-then-compare-then-write sequence that only ever catches a race that already resolved sequentially. (Multi-document transactions are a MongoDB replica-set feature — see §10 for the deployment implication.)

### 5.4 Human-in-the-loop and deadlines

A human-gated state parks on an external event exactly as an automated activity does — same durable park, differing only in who publishes. There is deliberately no worklist/assignment/escalation subsystem: who owns a piece of work is plain entity data flowing through the same fenced write path, not a product bolted into the runtime.

A state may declare a deadline — a durable timer racing the human decision. The timer stays fully domain-agnostic (it reads only its own seeded payload); exactly one downstream step knows what an entity is. The correctness subtlety here is the **epoch gate**: a deadline fires with the sequence number it was armed at, and the dispatcher drops the timeout if the entity's current sequence no longer matches — so a decision that beat the deadline cannot be double-applied by the late timer. The gate lives in the dispatcher, has a single home, and any future second source of stale events reuses it for free.

## 6. Persistence and schema ownership

### 6.1 Provider adapters behind contract-tested ports

Persistence lives in per-provider adapter libraries chosen at the composition root. The engines depend only on ports; the adapters implement them. This deployment uses the **MongoDB adapter**; the port set is also implemented and verified against other backends, and a single shared **contract test suite runs against each real backend**, which is the actual acceptance test that the abstraction is not secretly shaped like one database rather than a genuine seam.

Module-level stores are split one tiny assembly per module per provider from day one — an adapter carrying every module's store becomes a junk drawer whose dependencies point up into the whole system. The MongoDB adapter carries two serializer concerns the engine core deliberately does not: it scopes a JSON-object BSON serializer to exactly the three members that carry document data, and it widens the driver's restrictive object-serializer allow-list — by exactly the substrate's own namespace — so fan-out control data round-trips. That second one is a sharp trap worth the reviewer's attention: without the widening, a fan-out instance *persists* fine but fails to *deserialize* on resume and sticks "runnable" forever, and it stayed invisible until a durable timer proof exercised it on MongoDB because every earlier fan-out test ran in-memory. Both serializer facts are MongoDB-adapter concerns, and both must be registered before the first persist (the BSON class-map freeze is a one-way, process-global latch).

### 6.2 Schema is owned by the assembly that owns the data

Schema creation does **not** use a convenience "ensure-created"-style call that only acts the first time a physical database is seen. That shape is a fake-green machine: adding a table or an index silently never reaches an already-booted database while every test — each on a fresh database — passes. This failure mode was reproduced live in development (a split-out store created no schema; the defect surfaced hours downstream as an instance hung "runnable" against missing schema).

Instead, each provider adapter owns and applies its own schema at boot through a dedicated initializer port. On MongoDB that means **ensuring indexes and collections** — an operation that is idempotent and serialized server-side, so every pod can run it at startup with no coordination and no lock (this is a real simplification over an ORM-migration backend, and it is the reason multi-pod startup on MongoDB is boring — see §7.2). **Adding an index means adding it to the initializer**, and the index the concurrency design depends on (§8.3) is declared there by an explicit, greppable name rather than left to emerge from how a document key happens to be assembled.

The one silent-drift class MongoDB does have is not schema but **document-type mapping**: a domain property renamed while the driver maps it directly will silently orphan already-stored documents. The mitigation — routing a domain type through an explicit document type so a rename fails loudly — is applied to some types and not yet all, which is a live caveat for this deployment (§11).

### 6.3 Identity is minted by the domain

Identifiers are minted in the domain before any store sees the entity, never assigned by the store. Store-assigned identity leaks the store's type into the domain and, worse, made two backends order the same audit log differently — one by the store's insertion order, the other by the domain sequence — a divergence invisible behind a port whose whole point is provider-opacity, and green in tests only because every fact happened to append in order. The domain now mints the key and both backends order the log by the domain sequence; a build-error rule fails the build on any store-assigned-identity pattern (§9). This is the kind of cross-provider divergence that a single-backend deployment would never notice on its own, which is exactly why it is enforced structurally rather than left to a backend's default behavior.

## 7. Concurrency, durability, and multi-pod operation

This section is the one a reviewer of a *second deployment* should read most carefully, because it is where the honest limits live.

### 7.1 The correctness backstop versus the transparency layer

Per-entity correctness rests on **one mechanism: the sequence fence.** Every entity write is a fenced conditional statement carrying a monotonic sequence token; two genuinely concurrent writes cannot both land. This is the sole correctness backstop and it is never weakened.

On top of that sits a **per-entity distributed lock**, held by the dispatcher around the synchronous transition run. The lock does *not* provide correctness — the fence already does. It provides **transparency**: without it, the loser of a race terminates cleanly and its event is dropped (correct, but the caller must re-dispatch); with it, the loser waits on the lock and re-applies onto the winner's new state. If the lock substrate vanishes, behavior degrades to "correct but not transparent," never to "not correct."

The lock substrate is a single third-party distributed-lock provider — for this deployment, **MongoDB-backed collection locks** — backing **both** the per-entity lock *and* the substrate's own host-level lock, from one shared provider instance over the same MongoDB store everything else uses. There is no separate coordination store — an earlier hand-rolled Redis lock was removed once the unified substrate landed, which is what lets "one store for all data" hold without an asterisk, and it means the multi-pod deployment has no second piece of infrastructure to run or fail. The lock provider's mutual exclusion is verified against a real MongoDB instance.

### 7.2 Multi-pod startup

Every pod runs its schema initializers at boot before serving traffic. On MongoDB this is safe with **no coordination and no lease**, because ensuring indexes and collections is idempotent and serialized server-side — concurrent pods issuing the same index-ensure converge on the same result. This is a genuine advantage of the MongoDB backend for a multi-pod topology: there is no migration step to serialize across pods, so the whole class of "two pods race to migrate one database" simply does not arise here. (An ORM-migration backend would need an explicit boot-time lease for this; MongoDB does not, and that difference is why this section is short.)

### 7.3 Two honest concurrency limits

- **The lock is not reentrant per key.** A completion callback that dispatches back into the *same* entity synchronously, on the launching call stack, would self-deadlock. Every real completion path dispatches off-stack, and this is a hard, regression-guarded invariant — but it is a rule a new integration author must know.
- **Side-effect exactly-once is not provided.** The lock guards *state*, never side effects. An activity that must not run twice needs its own idempotency; the platform provides at-least-once launch and a fenced state write, not exactly-once side effects.

### 7.4 Observability

Every dispatch emits through the in-box diagnostics API only — never a specific telemetry-exporter type — so the library stays exporter-agnostic and the host decides collection. One trace per dispatch; **trace context is never persisted across a park/resume**, so a timer firing hours later starts its own root trace correlated by an entity-id tag rather than dragging a trace parent into stored state. A frozen tag vocabulary and a closed `outcome` set (transitioned / dropped-stale / dropped-unhandled / error) make the silent paths queryable — every silent-drop point emits both a span tag and a structured log line.

## 8. The service

### 8.1 A modular monolith

The service is a modular monolith: a composition root plus modules (a Workflows module and a Definitions module today), a shared transport substrate, and a shared cross-module contract kernel. Modules communicate only through narrow contract assemblies, never each other's internals — enforced at compile time (§9).

### 8.2 The request pipeline

The HTTP surface follows one contract. **A single base type is the only place a domain error becomes an HTTP status** (not-found → 404, validation → 400, conflict → 409, else 500), so two endpoints can never disagree on what a conflict looks like. Every route carries its own versioned literal segment with no global prefix, so one endpoint can change versions independently. Every failure response is a single problem-details contract, and an unhandled exception returns only a correlation id. Wire types are distinct from domain types; the calling actor comes from an ambient-caller seam, never a request body. Shape validation is colocated with the endpoint; business rules are modeled as typed error results, not exceptions.

### 8.3 The definition catalog

The Definitions module is a catalog of deployable workflow and statechart definitions, so a caller can discover what is runnable before asking to run it. Its design is worth the review's attention because it encodes several of the platform's tenets at once:

- **Definitions are immutable and versioned.** Stored text is written once at publish; no port method can rewrite it — the immutability is structural, not a remembered rule. Update means a new version. An entity pins a specific `(id, version)` at creation and replays that exact text for its whole life, so a later edit to the same id cannot change what an in-flight entity is running.
- **Delete is soft deprecation.** A deprecated version stops appearing in listings and accepts no new entities, but is served forever by its exact-version endpoint. A hard delete would strand any already-pinned entity far downstream of the delete that caused it.
- **Concurrent publishes are arbitrated by the store's uniqueness constraint plus a bounded recompute-and-retry, never a check-then-act pre-read** — a read-then-write guard races under load. On MongoDB this is an explicitly named unique index on `(id, version)`, declared by name in the schema initializer so the constraint the design depends on is greppable rather than emergent from how the document key is assembled. Two publishers computing the same next version collide on that index; the loser recomputes and retries within a bounded budget before surfacing a conflict.
- **Publish is content-hash idempotent against the latest *active* version** — republishing identical bytes returns the existing version and writes nothing, which is what stops a boot seeder from minting a new version on every process restart. The "active" qualifier is load-bearing: matching a deprecated head would make deprecating a definition's only version irreversible.

The catalog also illustrates the engine/service boundary's cost paid honestly. Its port lives in the *service* because it carries publish-audit and HTTP concerns that may not enter a library. The consequence — a narrow, read-only resolver port in the *engine*, implemented over this catalog — is named as a cost the next slice pays, not hidden. Two correctly-placed abstractions, rather than one that drags audit semantics into a reusable library.

## 9. Architecture enforcement (fitness functions)

Eight non-suppressible compile-time rules turn the load-bearing structural decisions into build errors. They form a coherent ladder, and each ships with a deliberate-violation proof, because a gate nobody has watched fail is an unverified gate.

```mermaid
flowchart LR
    subgraph endpoint["Endpoint / route contract"]
        r1["Endpoint must derive<br/>from the Result base"]
        r2["Analyzer-liveness self-check"]
        r3["Route must be a<br/>versioned literal"]
    end
    subgraph layer["Layer & ruleset integrity"]
        r4["Layer dependency map<br/>(inward-only)"]
        r5["Ruleset must exist"]
        r6["Ruleset must be well-formed"]
    end
    subgraph structural["Structural invariants"]
        r7["No store-assigned identity"]
        r8["Cross-module reach only<br/>via Contracts assembly"]
    end
```

- **Endpoint/route rules (three).** An endpoint must derive from the single Result-mapping base; a route must be a versioned string literal (treating "cannot verify" as failure); plus a self-check that the analyzer itself is live.
- **Layer and ruleset rules (three).** A type must not reference a layer the dependency map forbids (the map is wildcarded so one file covers every module); plus two guards on the ruleset file's own existence and well-formedness — because a check that passes because its config vanished is paperwork, and deleting a config file is not an edit a save-time hook would catch.
- **Structural rules (two).** No store-assigned identity (§6.4); and a module may reach another module only through its narrow contracts assembly, never its internals.

The rules are honest about their own limits — a cross-module reach through an inferred type name escapes the syntax-only check, and this is *documented* rather than papered over, because an undocumented analyzer gap is how a rule quietly becomes theater: a reviewer who believes a rule is airtight stops looking, which is worse than no rule.

One more automated gate runs in CI rather than the compiler: a generated-client drift check — the wire client is regenerated from the live API and must match what is committed, so an endpoint whose shape changes without a regenerated client fails the build.

## 10. Deployment and operations

- **Runtime and substrate.** A current .NET runtime hosting unmodified workflow-core 3.14.0 on its MongoDB persistence provider. The MongoDB driver is pinned at a version carrying a re-verified security patch on a transitive dependency; that pin is the one dependency constraint a MongoDB deployment inherits.
- **MongoDB must run as a replica set.** The atomic entity-write-plus-log-append (§5.3) uses a multi-document transaction, which MongoDB provides only on a replica set (a single-node replica set suffices for correctness, but a standalone `mongod` does not support the transaction at all). A multi-pod production topology will run a replica set regardless, but this is a hard requirement, not a tuning preference, and belongs in the deployment checklist.
- **Composition.** The host selects the MongoDB adapter and the MongoDB-backed lock substrate at startup and wires them through every port. Nothing is auto-discovered. The connection string is read *eagerly*, before the container is built, so MongoDB must be reachable at process start — a spec dump or a client-codegen run needs it up first.
- **Startup order.** Every pod runs its schema initializers (ensuring indexes and collections) after the container is built and before any hosted service starts, with no cross-pod lease needed (§7.2).
- **Backend portability.** MongoDB is the selected backend; the same port set is verified against other backends via the shared contract suite, so a future backend change is a contained adapter swap behind the existing ports, not a rewrite.
- **Configuration surface.** Small and explicit: a connection string, a dev-only actor header toggle (present only in development, and the header type is absent from the container entirely when off), and a test-timeout scaling knob for constrained CI runners.
- **Test discipline the deployment inherits.** The suite must run single-threaded at the build level (concurrent ephemeral-MongoDB instances under parallel load are a real flake source), and completion-wait deadlines scale on constrained runners while windows asserting a *non-event* deliberately do not. These are documented, load-bearing operational facts, not incidental quirks.

## 11. Maturity, caveats, and risks for the second deployment

The platform is deliberately honest about the line between proven and reasoned. For an architecture review, that line is the whole point.

**What is proven.** The no-fork substrate integration; the custom loader and binding model; branching and its two silent-failure traps; bounded retries and loud termination; the control structures and timers, including a durable timer across a genuine process restart; and the definition catalog's concurrent-publish arbitration (proven by *counting* logged collisions, not merely observing a gapless version run — a test that only checked versions could not tell the retry loop working from the loop never running). For persistence, MongoDB is verified at the **store-contract** level (the atomic write-plus-log commit, the sequence fence, non-mutation of the caller's copy), at the **lock-primitive** level (mutual exclusion against a real MongoDB instance), and for **fan-out persistence** (the serializer allow-list, exercised on real MongoDB).

**What is reasoned but not yet proven on this deployment's backend.** This is the section that changed most for a MongoDB target, and the first item is the one to weigh hardest.

- **The durable-transition and multi-pod proofs currently run on the other verified backend, not on MongoDB.** The end-to-end proofs that matter most for this platform — split-pointer crash recovery, the epoch gate's stale-timeout drop, concurrent-event serialization and the transparency lock, the escalation-timer race, and the *multi-host activity spine* — are all fixtured against a relational backend today, not MongoDB. The underlying code is provider-agnostic and MongoDB is contract-tested at the store and lock levels beneath it, so this is a coverage gap, not a known defect — but for a multi-pod MongoDB production deployment, these are exactly the behaviors whose value justifies the whole architecture, and they are not directly exercised on the backend and topology you will actually run. **Standing up the durable suite against a MongoDB (replica-set) fixture is the highest-value pre-deployment task.** It is a fixture-and-wiring effort, not a redesign, because the tests assert observable behavior through the provider-agnostic ports.
- **The MongoDB document-type retrofit is half done, and it is now live.** Some domain types route through an explicit document type so a property rename fails loudly; others are mapped directly by the driver, where a rename silently orphans stored documents. The design explicitly noted this exemption "expires the moment a MongoDB deployment exists" — this deployment is that moment. Completing the retrofit for the directly-mapped types is a bounded task and belongs before first production write, because the failure mode is silent data orphaning, the exact class this platform works hardest to eliminate.
- **Per-entity concurrency safety rests on off-stack dispatch and the sequence fence.** Both are guarded, but a new integration author who dispatches on-stack into the same entity will self-deadlock on the non-reentrant lock. Worth a one-line wiring rule in the deployment's integration guide.
- **The catalog listing full-scans.** Listing reads every version of every definition and folds in memory; the response is bounded by the number of distinct definitions but the *scan* grows without bound with every version ever published. Acceptable while the catalog is small; the fix is a server-side "latest-per-id" query (a `$sort` + `$group`/`$first` aggregation on MongoDB) scheduled alongside paging, not a rewrite.
- **Test-proven, not workload-proven.** The only consumers today are the test suite and a toy sample workflow. The binding model and the HTTP surface are assumptions the first real workload will stress. Expect to learn where they bend.
- **Side-effect exactly-once is out of scope by design.** The platform guarantees a fenced state write and at-least-once activity launch. Any activity whose double-execution is unacceptable must carry its own idempotency.

**Note on what a MongoDB target removes.** The multi-pod story is genuinely simpler here than on an ORM-migration backend: there is no boot-time migration step to serialize across pods (§7.2) and no second coordination store (§7.1). Those are real reductions in operational risk, not hand-waving — they are why this document's startup and locking sections are short.

**The one question worth putting to the review.** For a multi-pod MongoDB deployment, the riskiest single item is that the durability and multi-pod-coordination guarantees — the platform's core value — are proven on a *different* backend than the one you will run (see the first caveat above). It fails, if it fails, exactly where this platform is otherwise strongest, which is the worst place for an unexercised assumption. Standing up the durable test suite against a MongoDB replica-set fixture, and completing the document-type retrofit, are the two tasks to close before production — ahead of any new feature.
