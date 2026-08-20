# Shokunin.Workflows

A schema-driven orchestration engine library built on **unmodified workflow-core 3.14.0**. It replaces `WorkflowCore.DSL` with a custom JSON-to-`WorkflowDefinition` loader: workflow data is a Newtonsoft `JObject`, and each `SchemaStep<TInput,TOutput>` binds typed DTOs over it via JSONPath/JMESPath and DTO-derived JSON schemas.

## The one hard rule

**Never fork workflow-core.** Every customization goes through public extension points — custom step bodies, programmatically built `WorkflowDefinition`s, scoped serializers, the custom loader. If a capability cannot be reached through the public API, that is a wall to surface and design around, not a fork to cut. This invariant is what the entire design defends.

## Read before you act (progressive disclosure)

Load the deeper doc only when the task calls for it — do not front-load them all.

- **Before changing or extending the architecture** → `docs/adr/` (0000-0013). The settled, load-bearing decisions. Read the relevant one before reopening a question it already answers; if you genuinely disagree, write a superseding ADR rather than quietly diverging.
- **Before wiring a host, or answering "how do I consume this"** → `NOTES.md`. The registration and wiring contract, the DI-primary step-construction model, and the footguns it closes.
- **Before planning new capabilities or asking "what's next"** → `ROADMAP.md`. The committed follow-ons and the (not-yet-built) service phase.
- **Before touching branching, routing, or `maxRetries`** → this code rides on decompiled workflow-core internals with silent-failure traps: string→int `NextStep` (the string next-id is ignored at runtime), `Id==0` genesis, null-matching outcomes, and native retry being uncapped. ADR-0007 and ADR-0009 document them. Change it without reading them and you reintroduce silent stalls or unbounded retries.
- **Before touching persistence or serialization** → the `JObject` Bson serializer is Mongo-specific and scoped to exactly three members — `WorkflowInstance.Data`, `Event.EventData`, and `ExecutionPointer.EventData` (ADR-0006). Only Mongo and in-memory are verified. Never call `ScopedWorkflowDataSerialization.EnsureRegistered()` on a non-Mongo host — its guards will throw.

## Working here

- .NET 10. `global.json` pins SDK **10.0.102** (the machine default has a `dotnet sln add` bug). Build and test with `dotnet test Shokunin.sln -maxcpucount:1` — the `-maxcpucount:1` is required, not optional; see below.
- Tests: xUnit + FluentAssertions + EphemeralMongo. The Mongo-backed test project ships an `xunit.runner.json` that serializes collections — do not remove it; two `mongod` instances contending under parallel load is a real flake source. That same contention exists one level up, across the solution's three test PROJECTS: `dotnet test Shokunin.sln` without `-maxcpucount:1` launches one vstest invocation per project via MSBuild's own parallelism, so the engine's Mongo-backed tests and the service's `SkeletonAppFactory`-backed integration tests (each spinning up their own ephemeral Mongo, plus real child-process spawns for the kata launcher) contend and occasionally miss a bounded poll deadline or race workflow-core's host teardown — reproduced directly (1 failure in 18 solution-wide runs without the flag; the flaky project run alone, or the whole solution run with `-maxcpucount:1`, was reliably green over many repeated runs). `test.runsettings`'s `RunConfiguration.MaxCpuCount=1` does NOT fix this on its own — that setting only serializes multiple sources within a single vstest invocation, which is not what a solution-level `dotnet test` does; the MSBuild flag is the actual fix. If you are scripting or automating test runs (CI, hooks, other agents), always pass `-maxcpucount:1`.
- Steps are **DI-constructed** (register your concrete step types) with a parameterless reflection fallback; the loader fails fast at `Load()` when a type is neither DI-registered nor parameterless-constructible. Details in `NOTES.md`.
- The safety-critical claims (scoped serializer, `maxRetries` cap, unmatched-outcome fail-fast, no double-routing) are guarded by tests that assert **observable behavior**, not internal counters — because a green suite here has shipped a fake-green before. If you touch that code, keep the tests asserting behavior, and be suspicious of a pass you did not earn.
- `main` is protection-locked: land changes through a PR.
