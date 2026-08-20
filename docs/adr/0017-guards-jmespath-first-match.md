# 17. Guards are pure JMESPath expressions, evaluated first-match-wins; richer logic is a step, not grammar

Status: proposed

## Context

The statechart needs conditional routing: the same event leading to different target states depending on data — `build.succeeded` goes to `test` for a high-risk feature and straight to `deploy` otherwise. This is exactly where business-process platforms dig their own grave. The failure mode is a bespoke config language that grows one operator per pull request — an equality here, an `&&` there, arithmetic next — until it is accidentally Turing-complete, undocumented, untestable, and debuggable by no one. The task is to get conditional routing without opening that grave.

## Decision

**A guard is a JMESPath expression over the entity plus the activity's outcome; transitions for an event are an ordered list, and the first guard that holds wins, with an unconditional entry as the default.** JMESPath is already the sanctioned binding language of this engine (ADR-0005, path binding via JSONPath or JMESPath, never LINQ), so guards reuse a language the codebase already ships, depends on, and trusts, rather than inventing a second, weaker one beside it. Routing rides the existing outcome mechanism (ADR-0007) generalized from *selecting* a value to *computing* one: the transition's `when` computes a boolean over already-present data, and the machine takes the first `to` whose `when` is true.

The reason JMESPath is safe where a homegrown mini-language is not: it is bounded by construction — no recursion, no loops, no I/O, guaranteed to terminate — and its grammar is a fixed, published spec we do not own and therefore cannot grow into a tarpit one convenience at a time. The graveyard is dug by languages that accrete operators; adopting a closed, external one avoids the shovel entirely.

**The line that survives is not "no expressions" but "no side effects, no new information."** A guard may only read and compute over data already in the document. If a decision needs information not present — call a service, run an agent, derive state the activity did not already produce — that is an *activity* (a step, code) that emits its result as an event to route on, never a guard. JMESPath enforces the read-only half for free: it cannot perform I/O. An earlier design proposed a bespoke lookup-plus-bucket vocabulary to avoid "expressions"; it was dropped as a weaker reinvention of JMESPath, which the repo already has.

## Consequences

Guards cost a new domain zero code in the common case — conditional routing is data. Complexity is policed by taste and tests, not by banning syntax: every guard is unit-testable in isolation against fixture data and logs which branch it took when it routes, which is the same behavior-asserting discipline the engine already holds elsewhere. A guard that genuinely needs to compare two fields, or to key on state the activity does not already emit, is a step type — the sanctioned code seam of ADR-0015, not an excuse to grow the config grammar. Because guards are pure and total, they are also cheap and deterministic to replay from the transition log.

Guards are authored rooted at `data.<field>` (for example `data.riskLevel == 'high'`). This is a fixed cross-seam convention, not an incidental choice: at load time, `GuardPathScanner` extracts the `data.<field>` references out of each authored guard and checks them against the authored `dataSchema.properties`, failing the load if a guard references a field the schema does not declare. At runtime, `TransitionResolver` evaluates a guard against a context that wraps the entity data as `{"data": <entity data>}`, so the `data.<field>` root the guard was authored against actually resolves against that wrapper rather than against the entity data directly. `DataSchemaValidator`, by contrast, validates the raw, unwrapped entity data against the same `dataSchema` — it never sees the `{"data": ...}` wrapper. The wrap-for-guards / no-wrap-for-schema-validation split is deliberate and must be preserved by any future change to either path.

## Enforcement (planned)

A guarded transition routes the same event to different target states purely by data. A guard is exercised in isolation against fixture `JObject`s, including the boundary cases that pick the default. The branch actually taken is recorded in the transition log (ADR-0018), so a misroute is observable after the fact rather than silent.
