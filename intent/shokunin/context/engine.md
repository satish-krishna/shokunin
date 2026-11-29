```jsonc
{
  "repo": "engine",
  "system": "shokunin",
  "source_commit": "87aed51effc068474fe5c93b3887835648f46eb7",
  "built": "2026-11-28",
  "built_by": "SatishKrishna Pilla"
}
```

# Context: engine

The engine is the reusable core that runs long-lived, durable business processes described as data rather than code. It has two modes. **Workflows** are JSON recipes of steps, branches, loops, waits and timers that run once from start to finish. **Statecharts** describe a business item (a feature, an issue, a policy) that sits in a named state for days or months and moves when events arrive. The engine guarantees that only one event at a time changes an item, that every change is recorded, that a human decision can race a deadline, and that a crash neither double-applies nor loses a change. The Shokunin service relies on it for all orchestration; any other application could embed the same libraries. It runs on an unmodified open-source workflow library and never forks it.

## Domain terms

| Term | Meaning in this business |
|---|---|
| Workflow definition | A JSON document with an id, a version and an ordered list of steps; the first step is where it starts. |
| Step | One unit of work: it reads part of the workflow's data, does something, and optionally writes a result back. |
| Workflow data | One JSON document that travels with a running workflow; steps read from and write to it. |
| Outcome / branch | A step names a field of its result; each value of that field leads to a different next step, with an optional default. |
| Container step | A step holding other steps: for-each, if, while, parallel, recur, schedule. Bodies are one level deep only. |
| Timer step | Delay (pause), recur (repeat on an interval until a condition holds), schedule (run a block later without holding up the main flow). |
| Wait / publish | Park the workflow until a named external event with a matching key arrives, or announce such an event. |
| Failure policy | Per step: retry, suspend, terminate or compensate, with a retry interval, a retry cap, and what to do once the cap is reached. |
| Compensation | A designated "undo" step that runs when a step fails for good. |
| Statechart | A definition of states, the events each state accepts, and where each event leads. |
| Entity | One live item moving through a statechart: an id, a type, a current state, a status, a data record and a change counter. |
| Pin | An entity is tied at creation to one definition version and follows that exact text for its whole life. |
| Terminal state | A state that ends the entity's life and stamps a close time. |
| Event | A named message, optionally carrying data, sent to an entity. Its data is merged into the entity's data. |
| Guard | A condition on a transition, evaluated over the entity's data. The first transition whose guard is exactly true wins. |
| Activity | A workflow launched automatically when an entity enters a state. When it finishes, its result comes back as an event. |
| Entity status | In progress (the state runs an activity), waiting on human (no activity), completed (terminal), failed (an activity died), timed out (defined but never set today). |
| Deadline / escalation | A state may declare "after this long, emit this event". A durable timer races the human decision, and whichever arrives first wins. |
| Change counter (seq) | Goes up by one with every committed change; used to stop two writers overwriting each other and to drop events that arrive too late. |
| Transition log | Append-only history: from-state, event, guard that fired, to-state, who, when. |
| Data schema | A JSON Schema attached to a statechart that type-checks the entity's data on every write. Undeclared fields are allowed. |

## What users can do today

- **Definition author (workflows):** chain steps and branch on a result field with a default route; loop over a list (optionally in parallel), run a conditional block, repeat while a condition holds, run branches concurrently; pause, repeat on an interval, or schedule a block for later; park on an external event and resume with its data, or publish one; call any HTTP API as data, getting back status and body (including errors) to branch on; set per-step failure policy with retries, a cap, and a final action.
- **Definition author (statecharts):** declare states, an initial state and terminal states; per state, attach an activity, a deadline and an event map whose transitions are tried in order with optional guards; attach a data schema that is checked at load and on every write.
- **Host developer:** choose one store (Postgres or Mongo) and a matching lock provider, register step code, create entities, send events, list entities with filters and paging, and plug in the source of versioned definition text.
- **Not available:** SCXML XML input, parallel or history states, nested states, `else` on an if, nested containers, per-item write-back from loops.

## Rules the system enforces

Each rule carries one provenance tag: `seen in code`, `confirmed by engineer`, or `intent unknown`.

| # | Rule | Provenance | Note |
|---|---|---|---|
| C1 | A workflow must have a non-blank id, an integer version and at least one step. Every step needs an id that is unique across the whole workflow, including steps inside containers. | seen in code | ShokuninDefinitionLoader.cs:250-313 |
| C2 | A step either goes straight to a next step or branches on outcomes, never both. Branching requires naming the result field it branches on. | seen in code | SchemaStepBuilder.ValidateRoutingShape |
| C3 | Every next step, outcome target, default target and compensation target must name a step that exists. A step with no next step and no outcomes ends the workflow. | seen in code | SchemaStepBuilder; OnErrorApplier |
| C4 | When a branch's result field has a fixed set of values, every outcome must be one of them and the branch must cover them all or declare a default. When it cannot be checked up front and no default exists, an unmatched value at runtime ends the workflow as terminated, never a silent stall. | seen in code | ADR-0007; UnmatchedOutcomeGuardStep |
| C5 | A step may be only one kind of special step (for-each, if, while, parallel, delay, schedule, recur, wait, publish). Container bodies hold simple steps only: no nesting, no branching. | seen in code | ShapeMarkerValidation; ADR-0011 |
| C6 | Loop, parallel, recur and schedule bodies may not write results back into the workflow data; their effects must be external. If and while bodies may write. For-each needs a list of objects. | seen in code | ADR-0011 |
| C7 | A condition for if, while or recur must evaluate to a real true/false value; anything else ends the workflow as terminated. While and recur have no iteration limit. | seen in code | PredicateCondition; ADR-0011 |
| C8 | A timer interval is a duration such as `00:05:00` or `PT2H`, or a path read at runtime. It must not be negative, and a bad value ends the workflow as terminated. | seen in code | IntervalBinding.cs |
| C9 | A step's write location must be a plain dotted path; wildcards, filters and indexes are rejected at load. | seen in code | SimpleLocationPathGrammar |
| C10 | Every step's code must be available when the workflow loads, or the load fails immediately rather than stalling later. | seen in code | StepValidation.ValidateStepConstructible; ADR-0026 |
| C11 | A retry cap applies only to the retry policy. With cap N the step runs 1+N times; after that the workflow suspends (the default), terminates or compensates. Retrying again is not an allowed final action. | seen in code | OnErrorApplier; ADR-0008, ADR-0009 |
| C12 | The retry cap works only when the host wires the cap enforcer to the workflow engine; without it caps are silently ignored. The service wires it. | seen in code | ADR-0009; WorkflowsInitializer.cs:99 |
| C13 | A workflow step that declares no failure policy retries forever, once every 60 seconds. The engine's own built-in steps all end the workflow on failure instead. The engineer confirmed uncapped retry is not the intended default; see Known oddities. | confirmed by engineer | SchemaStepBuilder.cs:70-73 sets no behavior; the workflow library defaults to retry every 60s |
| C14 | A wait step has no timeout: it parks until the matching event arrives. An event published before the wait starts still matches. Only statechart deadlines bound a wait. | seen in code | EventWaitStep |
| C15 | The HTTP step always returns status and body as data (non-JSON bodies as text, empty bodies as nothing). It has no timeout, no address allow-list and no retry of its own. | intent unknown | HttpCallStep.cs. Presumably safe because only trusted authors publish definitions; not confirmed. |
| C16 | A statechart must have a non-blank entity type, at least one state, an initial state that exists, and every transition must lead to a state that exists. | seen in code | StatechartLoader.cs:15-31 |
| C17 | A statechart's data schema must be valid JSON Schema, and a guard that refers to a simple data field the schema does not declare is rejected at load. Checking complex guard expressions and activity data bindings is owed (ADR-0020 promises it); only simple guard references are checked today. | confirmed by engineer | StatechartLoader.cs:44-55; GuardPathScanner |
| C18 | For an event in a state, transitions are tried in the order written. The first with no guard, or whose guard is exactly true, wins. Nothing enforces that the unguarded fallback comes last. | seen in code | TransitionResolver.cs:23 |
| C19 | An event the current state does not handle is dropped: nothing changes, nothing errors, and the caller is told it was unhandled. | seen in code | ApplyTransitionStep.cs:106-114 |
| C20 | An event's data is merged into the entity's data before guards are evaluated, and the merged result is kept. Lists are replaced, not appended, and a later event can overwrite an earlier field. | intent unknown | ApplyTransitionStep.cs:73-75 |
| C21 | Entity data must satisfy the data schema at creation and on every transition. Declared fields are type-checked and undeclared fields pass. A violation rejects the write. | seen in code | DataSchemaValidator; ADR-0020 |
| C22 | The initial state of a statechart cannot run an activity, because creating an entity does not launch one. Such a definition fails the first time an entity is created from it; nothing flags it earlier. | seen in code | StatechartCatalog.cs:63 |
| C23 | After a transition, the entity's status follows the new state: terminal means completed with a close time, a state without an activity means waiting on human, a state with an activity means in progress. | seen in code | ApplyTransitionStep.cs:121 |
| C24 | A failed or completed entity is not closed to events: the next event its current state handles moves it on. For a failed entity this is the deliberate recovery path; an author closes a state by declaring no transitions out of it. | confirmed by engineer | ApplyTransitionStep.cs:63-115 checks neither status nor terminal state |
| C25 | Only one event at a time is processed per entity, behind a lock shared by every server. Waiting for the lock gives up after 30 seconds with a timeout. | seen in code | StatechartDispatcher.cs:155; ADR-0025 |
| C26 | Every entity change is a conditional write on its change counter. A stale write is rejected, and the change and its history entry commit together or not at all. Creating an entity with an id that already exists is a conflict. | seen in code | ADR-0022; EfEntityStore |
| C27 | A transition gets 30 seconds to finish. If it does not, the caller gets an error even though the entity may already have moved, and the rest of the run can still complete later outside the lock. | seen in code | StatechartDispatcher.cs:193, 254-264; issue #35 |
| C28 | If a transition's own work fails, the transition is abandoned, the entity is not advanced, and the event reports an error. There is no retry. | seen in code | StatechartDispatcher.cs:220; ADR-0022 |
| C29 | Event names beginning with `activity.` are reserved for the engine's own activity results. The engine only defines the prefix; refusing such events from callers is the service's job. | seen in code | ActivityConventions.cs |
| C30 | When an activity fails and the current state has no transition for the failure event, the entity is marked failed and closed where it stands, and the activity is not relaunched. If the state does handle the failure event, that transition is taken normally. | seen in code | ApplyTransitionStep.cs:82-103 |
| C31 | Entering a state with an activity launches it tagged with the entity and the change counter at entry. When it finishes, its final `event` and `payload` drive the next transition; no `event` means nothing happens beyond a warning. | seen in code | EnterStateStep.cs:63; ActivityOutcomeDispatcher |
| C32 | Entering a state with a deadline starts a timer tied to the entry counter. If it fires while the entity is still there, its event is applied; if the entity has moved on, it is dropped. The duration is only checked on entry, and whether the state handles the deadline's event is never checked, so an unhandled deadline silently does nothing. | seen in code | EnterStateStep.cs:73-121; EscalationTimerWorkflow.ParseAfter |
| C33 | When a decision beats a deadline, the old state's timer is cancelled on a best-effort basis: up to 10 attempts, 50 ms apart, over at most 200 running timers. A missed cancel is harmless because the late event is dropped. | intent unknown | EscalationCancellation.cs. The 10/50/200 limits are unexplained. |
| C34 | Finished activities are picked up live and by a background sweep that re-sends missed ones, looking at up to 1000 finished runs per status per pass. A duplicate is harmless because late events are dropped. After a finish, the engine waits up to 10 seconds for it to show in the store before leaving it to the sweep. | intent unknown | ActivitySweep.cs; ActivityOutcomeDispatcher.cs. The 1000-run window has no ordering or time limit. |
| C35 | An entity is always processed under its pinned definition version, never a newer one. Compiled definitions are cached forever, which relies on published versions never changing. | seen in code | StatechartCatalog.cs:12-18; ADR-0031 |
| C36 | Entity listing filters exactly on type, state and status, sorts by creation time or id in either direction with ties broken by id, and pages with a cursor. The engine sets no page-size ceiling; the service does. | seen in code | IEntityQuery; ADR-0034 |
| C37 | Ids sort by raw byte order on every store, so paging gives the same results on Postgres and Mongo. | seen in code | StatechartDbContext.cs:42; ADR-0034 |
| C38 | Each store creates or updates its own tables and indexes at startup. On Postgres, a model change without a matching migration fails the build's drift check. | seen in code | ADR-0029; EfModelDriftGate |

## Systems and integrations

- **Open-source workflow library (workflow-core 3.22.0):** runs workflows, timers, parked waits and resumption after restarts. Used unmodified, through its public extension points only.
- **Postgres:** default store for entities, transition history and the workflow library's own tables, and the default lock provider.
- **MongoDB:** alternative store and lock provider. Committing an entity change and its history together needs a replica set.
- **In-memory store:** tests only.
- **HTTP endpoints named in definitions:** any address an author writes. The engine knows nothing about the target.
- **Shokunin service:** supplies versioned definition text, wires the retry-cap enforcer, runs the activity sweep every 30 seconds, and sets the workflow polling interval to 250 ms.

## Known oddities

- The workflow library routes only on numeric step ids, so the loader converts every named step to a number, and the entry step must be number 0. Getting this wrong sends branches silently to the wrong step. `seen in code` (ADR-0007)
- The retry count includes the first failure, so a cap of N runs the step N+1 times. This off-by-one once shipped behind a passing test. `seen in code` (ADR-0009)
- Steps without a failure policy retry forever every 60 seconds (C13). The engineer called this unintended; the default should be bounded. `confirmed by engineer`
- Comments in the workflow definition model still say the retry cap is "parsed but not enforced". It is enforced. `seen in code` (ShokuninDefinition.cs:112, 195, 236)
- The `timed out` status exists, but nothing ever sets it: a deadline emits an ordinary event and the status follows the target state. The engineer confirmed that setting it is owed, not dropped. `confirmed by engineer`
- Load-time schema checks cover simple guard references only (C17). The engineer confirmed the rest of what ADR-0020 promises is owed. `confirmed by engineer`
- The in-process lock is not re-entrant. A callback that sends an event back into the same entity on the same call path would hang until the 30-second wait runs out, which is why every completion path sends from a detached task. `seen in code` (ADR-0025)
- A transition that times out does not stop: it hands back an unfinished run that can complete later outside the lock (C27). The dispatcher detects it and reports an error, but the window remains. `seen in code` (issue #35)
- The workflow library registers one internal publisher twice and stops it twice at shutdown, so shutdown deliberately swallows the resulting errors. `seen in code` (CLAUDE.md, WorkflowsInitializer)
- The in-memory runtime behaves differently from the durable one: it launches the initial state's activity and has no failed-activity handling. It exists for tests. `seen in code`
- Three engine tests are quarantined as flaky: cancelling an armed timer on decision, and the two stale-launch tests. `seen in code`
- The Postgres registration lets the workflow library create and migrate its own tables. `seen in code` (PostgresPersistenceRegistration.cs)
