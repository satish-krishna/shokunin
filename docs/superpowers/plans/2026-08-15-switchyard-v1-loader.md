# Switchyard v1 Loader Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax.

**Goal:** Build Switchyard's v1: a custom JSON→`WorkflowDefinition` loader (no dynamic-LINQ, no quotes) for a schema-binding orchestration engine on unmodified Workflow-Core 3.14.0 — leaf steps, branching, error handling — with the proven foundation ported production-clean.

**Architecture:** A clean `Switchyard.*` codebase. The loader parses the v1 JSON format and constructs `WorkflowDefinition` programmatically, carrying per-step config as direct setter-delegate `Inputs` and wiring branches via native `WorkflowStep.Outcomes`. `WorkflowCore.DSL` coexists (control structures) with `System.Linq.Dynamic.Core` overridden to 1.6.0 (CVE fix). Foundation components (scoped JObject serializer, `SchemaStep`, JSONPath/JMESPath binders + registry) are ported from the four spikes but implemented to the FINDINGS production caveats (scoped-not-global serializer, DI-injected registry, stateless binders).

**Tech Stack:** .NET 10, C#, WorkflowCore 3.14.0, WorkflowCore.Persistence.MongoDB 3.14.0, WorkflowCore.DSL 3.14.0, MongoDB.Driver 3.4.0, Newtonsoft.Json, System.Linq.Dynamic.Core 1.6.0 (override), JmesPath.Net, EphemeralMongo, xUnit, FluentAssertions.

**Spec:** `docs/superpowers/specs/2026-08-15-schema-binding-definition-format-design.md` (read it — the plan argues from it).

## Global Constraints
- NO fork of workflow-core. All via public extension points.
- Reference implementations to PORT live in the spike repos (`D:\Repos\workflow-binding-spike` — `SchemaStep`, `JsonPathBinder`, `JmesPathBinder`, `BinderRegistry`, `ScopedBindingRegistration`, the JSON-definition loader) and `D:\Repos\workflow-lock-spike`. **Port the proven patterns, apply the FINDINGS caveats — do NOT copy the throwaway shortcuts** (no global `DynamicDocumentSerializer` swap → use the scoped class-map member serializer; no static-per-generic registry → DI-injected; make binders stateless — fresh parser per call).
- Data model is `JObject`-as-`Data` directly (`IWorkflow<JObject>`); never a POCO wrapping a JObject.
- Workflow-level `bindingLanguage` only (no per-step override). Default `jsonpath`. No LINQ binder.
- Suite green after every task.

---

### Task 1: Scaffold + Mongo fixture + DSL/1.6.0 compatibility proof (§9.3)

**Files:** solution `Switchyard.sln`; `src/Switchyard/Switchyard.csproj` (lib); `src/Switchyard.Tests/Switchyard.Tests.csproj` (xUnit); `src/Switchyard.Tests/MongoFixture.cs`; `src/Switchyard.Tests/DslCompatTests.cs`.

**Interfaces:** `MongoFixture : IAsyncLifetime` (EphemeralMongo single-node replica set; `ConnectionString`, `DatabaseName`).

- [ ] Step 1: Write `DslCompatTests.Dsl_runs_a_trivial_workflow_with_dynamic_core_1_6_0`: add a **transitive override** `<PackageReference Include="System.Linq.Dynamic.Core" Version="1.6.0" />` in the test/lib project; load a trivial WorkflowCore.DSL JSON definition (a one-`WriteLine`-style leaf) via `IDefinitionLoader`, run it on a host, assert it completes. This proves the CVE-fix override doesn't break the DSL 3.14.0.
- [ ] Step 2: Run → fails until projects exist.
- [ ] Step 3: Scaffold both projects with the tech-stack packages pinned (incl. the 1.6.0 override); implement `MongoFixture` (port from the spike). Add a `ping` smoke test.
- [ ] Step 4: Run → green. `dotnet list package` confirms `System.Linq.Dynamic.Core` resolves to 1.6.0.
- [ ] Step 5: Commit `chore: scaffold Switchyard; prove WorkflowCore.DSL runs on System.Linq.Dynamic.Core 1.6.0`.

**Done when:** projects build; the DSL runs under the 1.6.0 override (CVE fix compatible); Mongo fixture works. If the DSL breaks under 1.6.0, STOP and report — the coexist story needs rethinking.

---

### Task 2: Bare programmatic WorkflowDefinition + native Outcomes routing (§9.1 core risk)

The riskiest unknown, proven with MINIMAL scaffolding before the foundation is ported.

**Files:** `src/Switchyard.Tests/ProgrammaticBranchingTests.cs` (+ a couple of tiny `StepBodyAsync` steps in the test project).

- [ ] Step 1: Write `ProgrammaticBranchingTests.Hand_built_definition_with_outcomes_routes_natively`: construct a `WorkflowDefinition` **in code** (NOT the fluent builder, NOT the DSL) — two/three `WorkflowStep`s, where the first is a trivial `StepBodyAsync` returning `ExecutionResult.Outcome("approve")`, and its `WorkflowStep.Outcomes` holds `IStepOutcome`s with **constant match-value delegates** (`_ => "approve"` → step B; `_ => "reject"` → step C). Register the definition with the host (via `IWorkflowRegistry`/`DefinitionStorage` or `host.Definitions`), run it, assert the "approve" branch (step B) executed and "reject" (step C) did not.
- [ ] Step 2: Run → fails.
- [ ] Step 3: Implement the hand-built definition + steps. Discover the exact 3.14.0 API for registering a programmatically-built `WorkflowDefinition` and the `IStepOutcome` shape (value delegate + `ExternalNextStepId`/`NextStepId`). Document what worked.
- [ ] Step 4: Run → green (approve routes to B, not C).
- [ ] Step 5: Commit `test: hand-built WorkflowDefinition routes via native Outcomes (no DSL, no fluent)`.

**Done when:** a programmatically-built definition with constant-delegate outcomes routes correctly via workflow-core's native mechanism — OR the wall is documented (if programmatic `WorkflowDefinition` construction/registration isn't viable via public API, the whole custom-loader approach needs rethinking; find out here).

---

### Task 3: Port the scoped JObject serializer (production-clean)

**Files:** `src/Switchyard/Persistence/JObjectBsonSerializer.cs`, `ScopedWorkflowDataSerialization.cs`; `src/Switchyard.Tests/ScopedSerializationTests.cs` (own assembly per the spike's finding — see note).

- [ ] Step 1: Write two tests: (A) a JObject-data workflow round-trips `Data` as `JObject` (Mongo re-read); (B) a separate `IMongoCollection<OtherDoc>` with an untyped `object` field decodes as the driver default `Dictionary<string,object>`, NOT `JObject` (the unfakeable no-blast-radius negative).
- [ ] Step 2: Run → fails.
- [ ] Step 3: Port the SCOPED class-map member serializer (amend `WorkflowInstance.Data`'s member serializer after workflow-core registers the class map, before freeze — via `RuntimeHelpers.RunClassConstructor`). NO global `BsonDefaults.DynamicDocumentSerializer` swap. Keep WALL guards. **Note:** because BsonClassMap freeze is process-global one-way, these tests need their own test assembly (`Switchyard.SerializationTests`) — set that up.
- [ ] Step 4: Run → both green.
- [ ] Step 5: Commit `feat: scoped JObject workflow-data serializer (no global blast radius)`.

**Done when:** JObject workflow data persists via the scoped member serializer; a separate doc type is unaffected; tests isolated in their own assembly.

---

### Task 4: Port binders + registry (production-clean: stateless, DI)

**Files:** `src/Switchyard/Binding/IPathBinder.cs`, `JsonPathBinder.cs`, `JmesPathBinder.cs`, `IBinderRegistry.cs`, `BinderRegistry.cs`; `src/Switchyard.Tests/BinderTests.cs`.

**Interfaces:** `IPathBinder.Select(JObject, string?) : JToken?`; `JsonPathBinder` (SelectToken); `JmesPathBinder` (**stateless — new `JmesPath` per `Select`**, fixing the FINDINGS thread-safety caveat); `IBinderRegistry.Resolve(string? language)` (default jsonpath; unknown → fail-fast naming it; no linq; case-insensitive; extensible). `BinderRegistry` is **DI-registerable** (constructed with its binders; injected — not a static-per-generic default).

- [ ] Step 1: Write `BinderTests`: JSONPath select; JMESPath projection (`items[*].price`) + function (`length(items)`); no-match null; JMESPath absent==null vs JsonPathBinder distinguishing (documented, tested); registry default/unknown/extensible/no-linq; **concurrency: run one `JmesPathBinder` from parallel tasks and assert no corruption** (the caveat this fixes).
- [ ] Step 2: Run → fails.
- [ ] Step 3: Port the binders + registry from the spike; make `JmesPathBinder` stateless; make `BinderRegistry` DI-injected.
- [ ] Step 4: Run → green (incl. the concurrency test).
- [ ] Step 5: Commit `feat: JSONPath/JMESPath binders + DI binder registry (stateless)`.

**Done when:** binders + registry ported clean; JMESPath binder is stateless (concurrency test green); registry DI-injected; no LINQ binder.

---

### Task 5: Port SchemaStep (with declarative outcome production)

**Files:** `src/Switchyard/Steps/SchemaStep.cs`; `src/Switchyard.Tests/SchemaStepTests.cs`.

**Interfaces:** `abstract SchemaStep<TInput,TOutput> : StepBodyAsync` with `InputPath`/`OutputPath`/`OutcomeFrom` (string, delegate-set), an injected `IBinderRegistry` + workflow `BindingLanguage`, `abstract Task<TOutput> Execute(TInput, IStepExecutionContext)`, and `abstract`/schema-hooks for the step's input/output JSON schema. `RunAsync`: read input slice (binder+InputPath) → `Execute` → write output at `OutputPath` → if `OutcomeFrom` set, evaluate it via the binder over the post-output data and return `ExecutionResult.Outcome(value)`, else `ExecutionResult.Next()`.

- [ ] Step 1: Write `SchemaStepTests`: two-step typed data flow (StepA output → StepB input via JObject, Mongo-persisted re-read); OutputPath writes-at-path; OutcomeFrom returns the selected value as the ExecutionResult outcome. Register scoped serializer (Task 3) + binder registry (Task 4).
- [ ] Step 2: Run → fails.
- [ ] Step 3: Implement `SchemaStep` (port + the OutcomeFrom production + DI binder resolution + OutputPath). No hard `(JObject)` cast without a clear diagnostic (fix the spike's caveat).
- [ ] Step 4: Run → green.
- [ ] Step 5: Commit `feat: SchemaStep with typed binding, OutputPath, and declarative OutcomeFrom`.

**Done when:** typed DTOs bind over JObject data + persist; OutputPath + OutcomeFrom work.

---

### Task 6: The custom loader — envelope + leaf steps + delegate Inputs (§9.2)

**Files:** `src/Switchyard/Loading/IStepTypeRegistry.cs`, `StepTypeRegistry.cs`, `SwitchyardDefinitionLoader.cs`, `SwitchyardDefinition.cs` (the parsed model); `src/Switchyard.Tests/LoaderLeafTests.cs`.

**Interfaces:** `IStepTypeRegistry.Resolve(string logicalName) : Type` (SchemaStep subtype; unknown → fail-fast). `SwitchyardDefinitionLoader.Load(string json) : WorkflowDefinition` — parse the v1 JSON (id, version, bindingLanguage, steps: id/stepType/inputPath/outputPath/next), resolve stepType via registry, build `WorkflowDefinition` with steps whose `InputPath`/`OutputPath` are set via **direct setter-delegate Inputs** (`(step,data) => step.InputPath = value`), workflow-level bindingLanguage applied, linear `next` wired as a single unconditional outcome.

- [ ] Step 1: Write `LoaderLeafTests.Linear_json_workflow_loads_and_binds_typed_dtos`: a v1 JSON string (two leaf SchemaSteps chained by `next`), loaded via `SwitchyardDefinitionLoader` (NOT the DSL), run, asserted via Mongo re-read. No `WorkflowCore.DSL` / dynamic-LINQ / quotes anywhere in this path.
- [ ] Step 2: Run → fails.
- [ ] Step 3: Implement the loader (parse → registry resolve → programmatic `WorkflowDefinition` with delegate Inputs, per Task 2's proven mechanism). Confirm no quotes/dynamic-LINQ needed.
- [ ] Step 4: Run → green.
- [ ] Step 5: Commit `feat: Switchyard JSON loader - leaf steps with delegate Inputs (no DSL)`.

**Done when:** a linear JSON workflow loads via the custom loader and runs with typed binding persisted — no DSL, no quotes.

---

### Task 7: Loader branching — outcomes / outcomeFrom / default (§9.1 full)

**Files:** modify `SwitchyardDefinitionLoader.cs`; `src/Switchyard.Tests/LoaderBranchingTests.cs`.

- [ ] Step 1: Write `LoaderBranchingTests`: a v1 JSON workflow with a branching step (`outcomes` + `outcomeFrom` + `default`). Run three instances whose data drives `outcomeFrom` to `approve`/`reject`/an unmatched value; assert each routes to `ship`/`cancel`/`default` respectively (Mongo-verified end states, distinct per branch).
- [ ] Step 2: Run → fails.
- [ ] Step 3: Extend the loader: `outcomes` → `WorkflowStep.Outcomes` with constant match-value delegates + resolved next-step ids; `default` → fallback outcome; wire the SchemaStep's `OutcomeFrom` from the definition. (Builds on Task 2's proven programmatic-Outcomes mechanism + Task 5's OutcomeFrom.)
- [ ] Step 4: Run → green (all three branches).
- [ ] Step 5: Commit `feat: Switchyard loader branching (outcomes/outcomeFrom/default)`.

**Done when:** a branching JSON workflow routes correctly across matched, alternate, and default outcomes.

---

### Task 8: Error handling + maxRetries/onExhausted (§9.4, §9.5)

**Files:** modify loader + `SchemaStep`/an error middleware as needed; `src/Switchyard.Tests/ErrorHandlingTests.cs`.

- [ ] Step 1: Write tests: (A) `onError: { behavior: retry, retryInterval, maxRetries: 2, onExhausted: suspend }` — a step that always throws retries exactly twice (assert via `ExecutionPointer.RetryCount` / execution count) then the workflow is **Suspended**, not looping forever; (B) `behavior: terminate` terminates; (C) `compensate` + `compensateWith` runs the compensation step.
- [ ] Step 2: Run → fails.
- [ ] Step 3: Map `onError` → `WorkflowStep.ErrorBehavior`/`RetryInterval`/`CompensationStepId`. Implement `maxRetries`: confirm native Retry is uncapped; enforce the cap by checking `ExecutionPointer.RetryCount` and escalating to `onExhausted` (default suspend) when reached — via the cleanest public mechanism (a step-error hook / middleware / a wrapper in the loader). Document the mechanism.
- [ ] Step 4: Run → green (retries capped, then suspends).
- [ ] Step 5: Commit `feat: onError behaviors + engine-enforced maxRetries with onExhausted`.

**Done when:** step-level error behaviors work from JSON; `maxRetries` caps native-infinite retry and escalates to `onExhausted`.

---

### Task 9: Load-time validation + runtime unmatched-outcome policy (§6, §7)

**Files:** modify `SwitchyardDefinitionLoader.cs` (validation); `SchemaStep`/loader (runtime policy); `src/Switchyard.Tests/ValidationTests.cs`.

- [ ] Step 1: Write tests: load-time rejects (with diagnostics) — unknown `stepType`; a `next`/`outcomes`/`default` target that doesn't exist; incompatible input/output schema-vs-path; branch non-exhaustiveness when the step's output schema declares the routing field as an enum (an `outcomes` key not in the enum, or an unhandled enum value with no `default`). Runtime: unmatched `outcomeFrom` value with no `default` → workflow **errors fast** with a diagnostic naming step + value (never a silent stall).
- [ ] Step 2: Run → fails.
- [ ] Step 3: Implement load-time validation (query the registry for each step's declared schema; cross-check paths + enum exhaustiveness) and the runtime unmatched-outcome fail-fast (in `SchemaStep`'s outcome production: if `OutcomeFrom` yields a value not in `outcomes` and no `default`, throw a diagnostic that errors the instance).
- [ ] Step 4: Run → green.
- [ ] Step 5: Commit `feat: load-time validation + fail-fast on unmatched outcome`.

**Done when:** bad definitions are rejected at load with diagnostics; branch exhaustiveness is checked via step-owned enum schemas; unmatched outcomes fail fast, never stall.

---

### Task 10: Switchyard v1 loader notes

**Files:** `NOTES.md` (or extend README).

- [ ] Step 1: Write the v1 loader notes: what's proven (leaf + branching + error/maxRetries from JSON, no DSL/dynamic-LINQ/quotes for the new format, CVE fixed via 1.6.0 override, scoped serializer, stateless binders, DI registry); the coexist-separate bridge (DSL still present for control structures); the committed follow-on (control structures + Saga blocks reimplemented in the loader → drop the DSL → one expression model); any walls or deviations found; how `bindingLanguage`/`stepType` registries are wired (DI).
- [ ] Step 2: Commit `docs: Switchyard v1 loader notes`.

**Done when:** NOTES.md records the v1 state, the bridge, and the committed follow-on.

---

## Self-Review
- Spec coverage: format+loader (T6-7), branching (T2 core, T7 full), error/maxRetries (T8), validation+runtime policy (T9), serializer+binders+SchemaStep ported clean (T3-5), DSL/1.6.0 coexist (T1), notes (T10). Control structures/Saga are spec-out-of-scope (follow-on).
- Risk order: §9.3 (T1), §9.1-core (T2), §9.2 (T6), §9.1-full (T7), §9.4/5 (T8) — riskiest programmatic-Outcomes proof is T2, before the loader stacks on it.
- Caveats applied (not copied): scoped serializer (T3), stateless binder + DI registry (T4), no hard-cast-without-diagnostic (T5).
- No placeholders: each task cites the spike reference to port + concrete test intent; the genuinely-unproven mechanics (T2 programmatic Outcomes, T8 maxRetries enforcement) are framed as discover-and-document, with a documented wall as an acceptable honest outcome.
