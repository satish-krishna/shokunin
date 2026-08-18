# Switchyard Service — Walking Skeleton Design

Status: draft (awaiting review)
Date: 2026-08-17
Author: SatishKrishna Pilla (with Claude)

## Why this exists

The `Switchyard` service is the deployable product the ROADMAP has been pointing at: a dotnet-jig-shaped host that consumes `Switchyard.Workflows` as a module, and eventually carries the monitoring UI, cluster-mode safety, and real business workflows. That whole phase is six subsystems, not one. This spec is the first and smallest of them — a walking skeleton whose only job is to prove the one seam nothing downstream can be built without: **does the library's host-integration contract (the one written in `NOTES.md`) survive intact inside a jig module, end to end, against real Mongo?**

It runs the toy "call an API and write a record" workflow. The ROADMAP is explicit that the toy does not count as one of the three real services — and it does not here. The toy is a fixture for validating plumbing, nothing more. Its value is that it exercises every registration and wiring point the contract demands, so that when the first real workflow arrives it lands on a seam already proven to hold.

## What this proves, precisely

`Switchyard.Workflows` today has exactly one consumer: its own test suite. That suite drives the loader through an in-process host and an ephemeral Mongo, with no service, no DI module boundary, and no HTTP surface around it. The host-integration contract in `NOTES.md` — register the four registries and the loader and the enforcer, resolve the loader from DI so its writes and the enforcer's reads share one store instance, call `EnsureRegistered()` before the first Mongo persist, attach the enforcer to `host.OnStepError` — has never been executed inside a real DI container that also runs FastEndpoints, hosted services, readiness gates, and container validation.

The walking skeleton is the first time that contract meets a real host. If any part of it is going to break — a lifetime mismatch, a startup-ordering trap, a serializer that needs to be registered before a persist that jig triggers earlier than the library expects — it breaks here, cheaply, against a toy, instead of later against a real workflow where the failure is tangled up with business logic.

## Decisions already settled (do not reopen without new information)

These were decided during brainstorming and are inputs to this spec, not open questions.

- **Workload = the toy workflow.** Not a real business service. The skeleton validates library-into-chassis integration only. Naming and building the first real service is a separate, later spec.
- **Monorepo, project reference.** The service lives in this repository (`D:\Repos\switchyard`) and references the library by project reference, not NuGet. Chosen for the tightest inner loop; NuGet packaging is deferred until a second consumer justifies a feed.
- **Single solution.** Both the library and the service live in the existing root `Switchyard.sln`. ADR-0001's "two build targets" means two deployable outputs (the library dll and the service app), which one solution produces. It never meant two `.sln` files. `dotnet test Switchyard.sln` from `CLAUDE.md` continues to work verbatim and now also covers the service.
- **Backend only.** The monitoring UI (jig / Angular) is a later subsystem. This skeleton exposes two HTTP endpoints and no UI.

## The invariant the monorepo forces us to hold

ADR-0001 splits the reusable engine from the deployable product. In a separate repo that split is a wall. In a monorepo it degrades to a convention, and ADR-0001 itself admits "Enforced by: no gate yet." So the design holds one line by hand:

> The project reference arrow points service → library, only ever. `Switchyard.Workflows` gains no reference to anything under the service subtree, and no hosting, UI, or product dependency. The day a UI or hosting assumption lands in the library, the split has quietly failed.

There is no machine gate for this yet. It is a review discipline for this spec and a candidate for a future analyzer, exactly as ADR-0001 anticipated for the service's own module edges.

## Architecture and layout

The engine library and the deployable service are two peer subtrees — `engine/` and `service/` — each with its own `src/` and `tests/`, so ADR-0001's split is legible in the filesystem and either half is a clean cut if it ever spins out to its own repo. (The library was originally at the repo root `src/`; it moved into `engine/` so the two build targets read as peers rather than one being privileged at the root.) The service is hand-built to the smallest dotnet-jig-shaped subset that runs — composition root, module discovery, the `Result<T>` and `ResultEndpoint` primitives, and one module. Jig's sample machinery (the Users and Notifications modules, EF Core, the auth handlers) is not cloned; we take the shape, not the sample.

With the repository crossing from one project into many, this is also the moment shared build configuration stops belonging in each csproj. A root `Directory.Build.props` carries the shared target framework and language settings, and a root `Directory.Packages.props` turns on central package management so every version is pinned once. Both are introduced up front and the existing library and test projects migrate onto them, so no project created afterward repeats a version or a target-framework line.

```
D:\Repos\switchyard\
  Directory.Build.props                   <- shared TFM / Nullable / ImplicitUsings / LangVersion
  Directory.Packages.props                <- central package versions (ManagePackageVersionsCentrally)
  Switchyard.sln                          <- single solution, holds both build targets
  engine\                                 <- the engine library, a peer subtree
    src\Switchyard.Workflows\
    tests\Switchyard.Workflows.Tests\
    tests\Switchyard.Workflows.SerializationTests\
  service\                                <- the deployable service, a peer subtree
    src\Switchyard.Host\                  composition root; workflow-core host lifecycle
    src\Switchyard.SharedKernel\          IModule, Result<T>, Error
    src\Switchyard.Web\                   ResultEndpoint base
    src\Switchyard.Modules.Workflows\
        Domain\           IToyRecordStore, ToyRecord
        Infrastructure\   Mongo record store; toy step types; workflow-core + library wiring
        Transport\        StartInstanceEndpoint, GetInstanceStatusEndpoint
        WorkflowsModule.cs        (IModule)
        toy-workflow.json         (embedded resource)
    tests\Switchyard.IntegrationTests\
```

Project references:

- `Switchyard.Modules.Workflows` → `Switchyard.Workflows` (the seam under test), plus `Switchyard.SharedKernel` and `Switchyard.Web`.
- `Switchyard.Host` → all modules and shared projects, mirroring jig's composition root.
- Nothing points back into the service from the library.

Module discovery mirrors jig exactly: `ModuleDiscovery` reflects over runtime libraries whose names start with `Switchyard.Modules.` (excluding `.Contracts`), instantiates each `IModule`, and calls `Register`. The Workflows module has no `.Contracts` assembly in the skeleton — nothing else calls it yet.

## Components — the wiring that is the actual point

Everything of value in this skeleton happens inside `WorkflowsModule.Register(IServiceCollection)`. This is where `NOTES.md`'s contract is transcribed into a jig module. If the module registers all of this correctly and the host boots and the toy completes, the seam holds.

```mermaid
flowchart TD
    Host["Switchyard.Host<br/>ModuleDiscovery -> IModule.Register"] --> Reg
    subgraph Reg["WorkflowsModule.Register(services)"]
        A["AddWorkflow(cfg => cfg.UseMongoDB(conn, db))<br/>workflow-core host, registry, Mongo persistence"]
        B["library registries (singletons):<br/>IStepTypeRegistry, IBinderRegistry,<br/>IStepSchemaProvider, IStepErrorPolicyStore"]
        C["SwitchyardDefinitionLoader (singleton, DI-resolved),<br/>StepErrorPolicyEnforcer (singleton)"]
        D["toy steps (transient, DI-constructed):<br/>CallApiStep(HttpClient),<br/>WriteRecordStep(IToyRecordStore)"]
        E["IToyRecordStore -> Mongo store (jig persistence-port shape)"]
        F["WorkflowsInitializer (IHostedService)"]
    end
    F --> Boot["startup sequence:<br/>1. ScopedWorkflowDataSerialization.EnsureRegistered()<br/>2. def = loader.Load(toy-workflow.json)<br/>3. workflowRegistry.RegisterWorkflow(def)<br/>4. host.OnStepError += enforcer.Handle<br/>5. host.Start()"]
```

Load-bearing details, each traceable to `NOTES.md`:

- **The loader is resolved from DI, never hand-constructed.** Its constructor takes `(IStepTypeRegistry, IStepErrorPolicyStore, IStepSchemaProvider, IBinderRegistry, IServiceProviderIsService)`. Registering it as a singleton and resolving it from the same container is what makes the loader's `maxRetries` writes and the enforcer's reads land on one `IStepErrorPolicyStore` instance by construction. MS DI supplies `IServiceProviderIsService` automatically; no extra registration.
- **The toy steps are DI-constructed on purpose.** `CallApiStep` injects an `HttpClient` (via `IHttpClientFactory`); `WriteRecordStep` injects `IToyRecordStore`. This exercises the library's *primary* construction path — `ConstructBody` resolving `GetService(BodyType)` — rather than the parameterless reflection fallback. The skeleton deliberately does not test the trivial path, because the real path is the one a real service uses.
- **`EnsureRegistered()` runs before the first persist.** The scoped `JObject` Bson serializer is Mongo-specific and must be registered before workflow-core writes any instance. It is called first in the initializer, ahead of `host.Start()`.
- **The enforcer is attached, not wrapped.** `host.OnStepError += enforcer.Handle`. The library ships no `AddSwitchyardWorkflow` wrapper by design; the wiring is explicit and lives in the initializer.

## Data flow — the toy workflow

```mermaid
sequenceDiagram
    participant C as Client
    participant SE as StartInstanceEndpoint
    participant H as IWorkflowHost
    participant W as toy workflow
    participant API as configured API (stubbed in tests)
    participant M as Mongo
    C->>SE: POST /instances { seed }
    SE->>H: StartWorkflow("toy", seed)
    H-->>SE: instanceId
    SE-->>C: Result.Ok(instanceId)
    H->>W: run
    W->>API: CallApiStep: GET configured URL
    API-->>W: response -> bound into Data (outputPath)
    W->>M: WriteRecordStep: persist ToyRecord (durable side effect)
    W->>M: workflow-core persists instance (Complete)
    C->>SE: GET /instances/{id}
    SE->>M: read WorkflowInstance
    SE-->>C: Result.Ok(status + Data snapshot)
```

- **`POST /instances`** seeds and starts an instance, returning `instanceId` in a `Result`. Follows jig's `ResultEndpoint<TReq, TResp>` and `SendResultAsync`.
- **`GET /instances/{id}`** reads the persisted `WorkflowInstance` and returns its status plus a snapshot of `Data`. Read-only; no streaming (consistent with the ROADMAP's poll-not-stream stance for v1).
- **`CallApiStep`** performs an HTTP GET against a configured URL and binds the response into `Data` via `outputPath`. The URL is configuration. In tests it points at a loopback or in-process stub — CI never depends on an external service's uptime.
- **`WriteRecordStep`** writes a durable `ToyRecord` to Mongo through `IToyRecordStore`. This is a *real* side effect, separate from workflow state, and it is the thing the integration test asserts on. It is deliberately not just a mutation of `Data`, because "write a record" is the point: a side effect the orchestration causes in the outside world.

The toy workflow definition is a single embedded JSON resource. There is no upload, versioning, or registration API in this skeleton — definition management is the product-surface subsystem and a separate spec.

## Error handling

The skeleton invents no error-handling of its own; it rides the library's contract and jig's result envelope.

- **Engine errors.** `maxRetries` is enforced by the library's `StepErrorPolicyEnforcer` attached to `host.OnStepError` — native workflow-core retry is uncapped, which is the entire reason the enforcer exists (ADR-0008, ADR-0009). The runtime unmatched-outcome fail-fast is already in the loader. The skeleton changes none of this; it wires it and lets it work.
- **Transport errors.** Expected failures (bad request, unknown instance id) travel as jig's `Result<T>` and are mapped to HTTP status by `SendResultAsync` in one place, following ADR-0003 of dotnet-jig.
- **The genuine integration risk.** workflow-core's `IWorkflowHost.Start()` lifecycle versus jig's `ReadinessGate`, `ValidateOnBuild`, and `ValidateScopes`. The host must start after the container validates and after `EnsureRegistered()` runs, but the initializer must not deadlock against the readiness gate. This ordering is called out as a thing to confirm empirically during implementation, not to hand-wave. It is the section most likely to surface a surprise.

## Testing — the proof it walks

One integration test, no more, mirroring the library's stack: xUnit, FluentAssertions, and EphemeralMongo. It boots the `Switchyard.Host` via `WebApplicationFactory` against an ephemeral Mongo, with `CallApiStep`'s URL pointed at an in-process stub. It `POST`s to start the toy workflow, polls `GET /instances/{id}` until the status is `Complete` (with a bounded timeout so a stall fails loud instead of hanging), and asserts that the `ToyRecord` landed in Mongo.

The assertion is on **observable behavior** — a record present in the store, an instance reaching `Complete` — not on internal counters or mock call-counts. This is the same discipline the library's safety-critical tests hold, and for the same reason: a green suite here has shipped a fake-green before.

**Test-parallelism constraint (mandatory).** The library's `xunit.runner.json` serializes collections within its own assembly only; it does nothing across assemblies. With both the library's Mongo tests and the service's Mongo tests in one solution, a single `dotnet test Switchyard.sln` would run the two assemblies in parallel by default — two `mongod` fleets contending at once, the exact flake the project has fought before, now with a larger blast radius. Therefore the service test project ships its own `xunit.runner.json` with `parallelizeAssembly: false` and `parallelizeTestCollections: false`, matching the library's, so the Mongo-backed assemblies do not overlap. This is a constraint of running both test projects together, not an argument for a second solution.

## Out of scope (so scope cannot creep)

Each of these is a later, separate spec:

- The monitoring UI (jig / Angular, polling Mongo).
- Definition upload, versioning, and a registration API — the product surface.
- More than one workflow; any real business workflow.
- Cluster mode and the fenced + renewing distributed lock (design and spike already exist; parked).
- The failure-injection harness (belongs with the lock work, where reproducing double-execution RED precedes proving the fix GREEN).
- Auth beyond jig's minimum.
- Template parameterization of the service — deferred until service #2, per the ROADMAP's build-by-hand discipline.

## Open items to resolve during implementation

- Confirm the exact startup ordering between `EnsureRegistered()`, `host.Start()`, and jig's readiness gate, empirically, on a booted host.
- Confirm the workflow-core Mongo persistence package and its `UseMongoDB` configuration surface against the pinned workflow-core 3.14.0.
- Decide the `ToyRecord` collection and database naming, reusing the same Mongo instance workflow-core persists to.
