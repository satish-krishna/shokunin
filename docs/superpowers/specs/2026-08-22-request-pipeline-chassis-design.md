# Request pipeline chassis (Slice 0) — design

Date: 2026-08-22
Status: proposed
Slice: 0 of 5 in the API surface arc

## Context

The service is about to grow a real HTTP surface. Four feature slices follow this one — a
definition catalog, statechart runtime hosting with point reads, durable command intake, and an
entity query surface. Roughly twenty endpoints in total.

The service's request pipeline is not ready to receive them. Measured against the six moves in
Part 3 of the webapi blueprint (`/e/Repos/blog/articles/dotnet-web-api-blueprint`), the service
today has one and a half:

| Blueprint move | State in `service/` |
|---|---|
| Endpoint patterns (REPR, one class per request) | Present — `ResultEndpoint` and one endpoint follow it |
| Contracts and versioning | **Absent** — no `/v1` prefix, no OpenAPI document, no explorer |
| Request validation | **Absent** — no validators anywhere |
| Results and modeled failure | Present — `Result`/`Error`/`ResultEndpoint` copied from jig |
| Exception handling (one error contract) | **Absent** — no `AddProblemDetails`, no fallback handler |
| Async and cancellation | Partial — tokens are threaded, no banned-API gate |

The meta layer (Part 8) is in a worse state, because it is not merely absent but wrong. The three
files under `.claude/skills/` are byte-identical copies of dotnet-jig's. `create-endpoint`
instructs an agent to read `docs/adr/0003-result-envelope.md` and `docs/adr/0005-ambient-caller.md`
— in this repository those numbers belong to "JObject as workflow data" and "path binding:
JSONPath/JMESPath, no LINQ". It directs output to `src/Modules/<Module>/Jig.Modules.<Module>/Transport/`,
a path that does not exist here. It requires `Policies("<scope>")`, and this service has no
authentication. It closes by running `bun run codegen`, which this repository does not have.

Part 8 names this exact failure as the cost of shipping skills: *a skill that drifts from the code
teaches the wrong pattern with confidence.* The drift is already realized. An agent invoking
`create-endpoint` in this repository today reads two unrelated ADRs about path binding and then
writes a file into another repository's directory layout.

Building the chassis once, before the feature slices, means every endpoint in slices 1 through 4
is blueprint-shaped by construction rather than retrofitted four times.

## Goals

1. A caller parses exactly one error contract across validation failures, modeled failures, and
   unexpected faults.
2. Routes are versioned from the first published endpoint, not after the first breaking change.
3. The API describes itself and is browsable.
4. Identity reaches a module as an ambient abstraction, so the statechart transition log's actor
   field has one source and endpoints never read it from a request body.
5. The repository's agent-facing artifacts describe this repository.

## Non-goals

Explicitly out of scope for this slice, each with the slice that owns it:

- **Authentication and authorization.** No JWT, no API key, no policies. Slice 0 lands only the
  `ICurrentUser` seam and an anonymous implementation. Porting jig's `Security/` folder is its own
  slice, after the feature slices, and ADR-0027 records it as a known open edge.
- **Generated clients and a codegen drift gate.** Part 8's decision 2 requires a TypeScript
  toolchain this repository does not have. Deferred; the OpenAPI document this slice adds is the
  prerequisite, so nothing here blocks it later.
- **CI gates.** No workflow file. The repository already lands changes through PRs against a
  protected `main`.
- **A banned-API analyzer for sync-over-async.** Named in Part 3's decision 6 as a meta-layer move;
  not built here.
- **Any statechart or workflow behavior.** This slice adds no domain endpoint, no port, and no
  table.

## Design

### 1. Versioned routes

`app.UseFastEndpoints(c => c.Endpoints.RoutePrefix = "v1")` in `Shokunin.Host/Program.cs`.

The one existing endpoint moves from `/instances/{id}` to `/v1/instances/{id}`, and
`TriageWorkflowTests` line 105 moves with it. Health check routes are mapped through
`app.MapHealthChecks`, outside FastEndpoints, so `/health/live` is unaffected and stays unversioned
— an ops probe is not part of the published contract.

### 2. OpenAPI document and explorer

Add `FastEndpoints.Swagger` and `Scalar.AspNetCore` to `Directory.Packages.props`, matching the
versions dotnet-jig pins (`8.2.0` and `2.16.18` respectively), verified on nuget.org at
implementation time rather than transcribed from memory.

```csharp
builder.Services.AddFastEndpoints(...).SwaggerDocument(o =>
    o.DocumentSettings = s => { s.Title = "Shokunin API"; s.Version = "v1"; });
// ...
app.UseSwaggerGen();
app.MapScalarApiReference(o => o.WithOpenApiRoutePattern("/swagger/v1/swagger.json"));
```

The document is generated through FastEndpoints.Swagger rather than .NET's built-in OpenAPI
package. Part 3 records the reason: the built-in package pulls a vulnerable `Microsoft.OpenApi`
transitively, and generating through the endpoint framework keeps it out of the graph entirely.

The existing `endpointAssemblies.Length > 0` guard in `Program.cs` stays. FastEndpoints 8.2.0 throws
when it initializes and finds zero endpoint declarations, and the Swagger and Scalar registrations
go inside the same guard for the same reason.

### 3. One error contract

Three failure classes currently produce three different response shapes. After this slice they
produce one.

```csharp
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<FallbackExceptionHandler>();
// ...
app.UseExceptionHandler();
app.UseFastEndpoints(c =>
{
    c.Endpoints.RoutePrefix = "v1";
    c.Errors.UseProblemDetails();
});
```

`FallbackExceptionHandler` lands in `Shokunin.Web` beside `ResultEndpoint`, implementing
`IExceptionHandler`: it logs the exception with `HttpContext.TraceIdentifier` as a correlation id
and returns a 500 ProblemDetails carrying that id and nothing else. No exception message, no stack
frame, no inner exception reaches the caller. The correlation id is what ties a caller's report to
the log line.

`ResultEndpoint`'s existing `ErrorKind` to status mapping is unchanged. `c.Errors.UseProblemDetails()`
is what makes FastEndpoints render its own validation failures in the same shape, closing the last
of the three.

```mermaid
flowchart LR
    R[Request] --> V{Validator}
    V -- fails --> P400["400 ProblemDetails"]
    V -- passes --> H[HandleAsync]
    H --> S{"Result of T"}
    S -- success --> OK["200 body"]
    S -- "Error.Kind" --> PE["404 / 400 / 409 ProblemDetails"]
    H -- throws --> F[FallbackExceptionHandler]
    F --> P500["500 ProblemDetails + correlationId"]
```

### 4. The ambient caller

`ICurrentUser` lands in `Shokunin.SharedKernel`, following jig's ADR-0005: a small shape,
deliberately not `ClaimsPrincipal`, so HTTP and claims never reach a module.

```csharp
namespace Shokunin.SharedKernel;

public interface ICurrentUser
{
    bool IsAuthenticated { get; }

    /// <summary>The value written to a statechart TransitionRecord's By field, for example
    /// "user:pm" or "svc:kata-runner". Null when the caller is unauthenticated.</summary>
    string? Actor { get; }

    IReadOnlySet<string> Scopes { get; }
}
```

This diverges from jig deliberately. Jig exposes `PseudoKey? UserId`, a Guid, because its Users
module keys on one. Shokunin's consumer is `TransitionRecord.By`, a nullable string already carrying
a prefixed form (`"user:pm"` in `HitlResumeTests`). Projecting a Guid and re-prefixing it at every
call site would be a translation with no reader. `Actor` is the shape this repository's audit record
actually consumes.

The host registers `AnonymousCurrentUser` — `IsAuthenticated: false`, `Actor: null`, empty scopes.
Endpoints in later slices read `ICurrentUser.Actor` and never accept an actor from a request body,
so swapping in a real implementation is one host registration and touches no endpoint.

**The consequence, stated plainly:** until authentication lands, every transition log entry written
through the HTTP edge records `By = null`. An unauthenticated caller is unattributed. That is the
honest outcome, and it is better than a body-supplied actor, which would produce an audit trail that
looks trustworthy and is not.

**One accommodation for dogfooding.** Slices 2 and 3 are driven by hand over HTTP, and a transition
log with no actor in it is hard to read. `HeaderCurrentUser` reads an `X-Shokunin-Actor` request
header, and the host registers it *only* when `Security:AllowActorHeader` is `true`, a setting that
defaults to `false` and is set in `appsettings.Development.json` alone. When the flag is off the
header is not read and cannot be read — the implementation is not in the DI graph. Endpoints are
unaffected either way; they see `ICurrentUser`. The cost is one config flag that must never be true
in a deployed environment, and ADR-0027 records it as a deliberate, dated, dev-only affordance to be
deleted when the auth slice lands.

### 5. Request validation convention

No validator ships in this slice, because no production endpoint in this slice takes a meaningful
body. What ships is the convention, recorded in ADR-0027 and enforced by the `create-endpoint`
skill: shape validation is a `Validator<TRequest>` colocated in the module's `Transport` folder
beside the request it guards; business rules stay in the service and return a modeled `Error`.
FastEndpoints bundles FluentValidation, so no package reference is added.

### 6. ADR-0027: the request pipeline contract

A new ADR in `docs/adr/`, in the repository's existing Nygard format with an `## Enforced by`
section, recording:

- One endpoint is one class in a module's `Transport` folder, with its request and response records
  beside it.
- `ResultEndpoint<TRequest, TResponse>` is the only place an `ErrorKind` becomes an HTTP status. A
  handler writes no status code and no `if` for an expected failure.
- Wire types are distinct from domain types. A response record is never a domain entity, never an
  engine type such as `EntityInstance`, and never a raw `JObject` stringification.
- Routes are versioned under `/v1`. Health probes are not.
- Every response shape — validation, modeled failure, unexpected fault — is ProblemDetails.
- The actor comes from `ICurrentUser`, never from a request body.
- Shape validation is a colocated `Validator<TRequest>`; business rules are modeled failures.

`## Enforced by` will be honest about strength. The `ResultEndpoint` base structurally prevents an
endpoint from inventing a status mapping *if it is used*; nothing prevents an endpoint from
deriving directly from `Endpoint<TRequest, TResponse>` and hand-writing statuses. The remaining
rules are enforced by the `create-endpoint` skill and by review. Part 8 calls this the least
machine-checkable decision in a series about machine-checking things; the ADR will say so rather
than overclaim. A Roslyn analyzer that fails the build on a module endpoint not deriving from
`ResultEndpoint` is the obvious future gate and is named in the ADR as such, not built here.

### 7. The three skills, rewritten for this repository

`.claude/skills/create-endpoint`, `create-domain-service`, and `create-infrastructure` are rewritten
rather than patched. Each currently describes dotnet-jig; the correct output is a description of
Shokunin, and diffing toward that from a wrong file is slower and leaves residue.

For `create-endpoint`, concretely:

- Read `docs/adr/0027-request-pipeline.md` first, not jig's 0003 and 0005.
- Emit into `service/src/Shokunin.Modules.<Module>/Transport/`.
- Derive from `ResultEndpoint<TRequest, TResponse>`; add `AllowAnonymous()`, and state that
  `Policies(...)` does not apply until the authentication slice lands.
- Read the actor from `ICurrentUser`, never from the request body.
- Add an integration test in `service/tests/Shokunin.IntegrationTests/` driven through
  `SkeletonAppFactory`, and note the environment-variable configuration constraint that factory
  documents.
- Run `dotnet test Shokunin.sln -maxcpucount:1`. No `bun run codegen`.

`create-domain-service` and `create-infrastructure` are rewritten against this repository's actual
persistence shape: per-provider adapter libraries chosen at the composition root (ADR-0021), the
domain-shaped port with a shared contract test run against every adapter (Part 5's pattern, already
used by `TriageDecisionStoreContractTests`), and DI-constructed steps (ADR-0026).

### 8. READMEs

The blueprint documents components with README files. Three land here:

- `service/README.md` — what the service is, how to run it, how a request flows, where endpoints
  live, and a pointer to ADR-0027 and the `create-endpoint` skill.
- `service/src/Shokunin.Web/README.md` — the shared transport pieces: `ResultEndpoint`, the error
  contract, `FallbackExceptionHandler`, and the rule that nothing module-specific belongs here.
- `.claude/skills/README.md` — what the three skills are for and the standing obligation to update
  them when ADR-0027 changes, so the drift this slice is fixing is at least visible next time.

## Files touched

**New**

- `service/src/Shokunin.Web/FallbackExceptionHandler.cs`
- `service/src/Shokunin.SharedKernel/ICurrentUser.cs`
- `service/src/Shokunin.Host/Security/AnonymousCurrentUser.cs`
- `service/src/Shokunin.Host/Security/HeaderCurrentUser.cs`
- `service/src/Shokunin.Host/Security/SecurityOptions.cs`
- `docs/adr/0027-request-pipeline.md`
- `service/README.md`, `service/src/Shokunin.Web/README.md`, `.claude/skills/README.md`

**Rewritten**

- `.claude/skills/create-endpoint/SKILL.md`
- `.claude/skills/create-domain-service/SKILL.md`
- `.claude/skills/create-infrastructure/SKILL.md`

**Modified**

- `Directory.Packages.props` — add `FastEndpoints.Swagger`, `Scalar.AspNetCore`
- `service/src/Shokunin.Web/Shokunin.Web.csproj` — the two new package references
- `service/src/Shokunin.Host/Program.cs` — route prefix, Swagger, Scalar, ProblemDetails,
  exception handler, `ICurrentUser` registration
- `service/src/Shokunin.Host/appsettings.Development.json` — `Security:AllowActorHeader: true`
- `service/src/Shokunin.Modules.Workflows/Transport/GetInstanceStatusEndpoint.cs` — conform to
  ADR-0027: a typed response instead of a stringified `JObject`
- `service/tests/Shokunin.IntegrationTests/TriageWorkflowTests.cs` — the `/v1` route

## Testing

TDD applies; each behavior gets a failing test first. All are integration tests through
`SkeletonAppFactory`, asserting observable HTTP behavior rather than registration state —
consistent with this repository's standing rule that safety-critical claims are proven by behavior,
because a green suite here has shipped a fake-green before.

1. **Versioning.** `GET /v1/instances/{id}` returns 200 for a known instance; `GET /instances/{id}`
   returns 404. Both assertions matter: the second proves the prefix actually applied rather than
   being additive.
2. **Unknown instance is ProblemDetails 404.** Content type `application/problem+json`, and the body
   parses as ProblemDetails.
3. **Validation failure is the same shape.** A test-only endpoint declared in the integration test
   assembly, carrying a `Validator<TRequest>`, returns 400 as `application/problem+json`. A test-only
   endpoint rather than a skipped test, because the claim being proven is a pipeline property and
   must not wait for slice 1.
4. **Unexpected fault leaks nothing.** A test-only endpoint that throws returns 500 as ProblemDetails
   with a `correlationId` extension, and the body contains neither the exception message nor the
   word `Exception`.
5. **The explorer and document are reachable.** `GET /swagger/v1/swagger.json` returns 200 and valid
   JSON listing the `/v1/instances/{id}` path.
6. **The actor seam.** With `Security:AllowActorHeader` false (the default), an `X-Shokunin-Actor`
   header is ignored and `ICurrentUser.Actor` resolves null. With it true, the header value is
   returned. Asserted through a test-only endpoint that echoes `ICurrentUser.Actor`.
7. **Boot still succeeds.** The existing `BootSmokeTests` and `TriageWorkflowTests` stay green,
   which also proves `ValidateOnBuild`/`ValidateScopes` still pass with the new registrations.

Test-only endpoints live in the integration test assembly, which must therefore be added to the
host's endpoint assembly set for those tests. The mechanism is `SkeletonAppFactory` overriding the
FastEndpoints assembly list rather than a production code path, so no test-only endpoint can reach a
deployed host.

Run with `dotnet test Shokunin.sln -maxcpucount:1`.

## Costs and risks

**Version discipline before a second caller exists.** Part 3 names this: `/v1` is pure overhead
until the first breaking change. Accepted, and cheap now versus a migration later.

**Two more packages in the graph.** `FastEndpoints.Swagger` and `Scalar.AspNetCore`. Both are
already load-bearing in dotnet-jig, which is this service's template.

**The dev actor header is a real footgun.** A config flag that must never be true in a deployed
environment is exactly the kind of thing that ends up true in a deployed environment. Mitigations:
default false, set only in `appsettings.Development.json`, the implementation absent from the DI
graph when off, and a dated deletion note in ADR-0027. If reviewers judge that insufficient, the
fallback is to drop the header entirely and accept `By = null` during dogfooding.

**Test-only endpoints in the host's assembly set.** Points 3, 4, and 6 need endpoints that do not
belong in production. Confining them to the test assembly and wiring them only through
`SkeletonAppFactory` is the containment; the risk is that the factory's assembly override drifts
from the production `Program.cs` path it is meant to mirror, so the tests would prove a pipeline
the deployed host does not have. Point 1, 2, 5, and 7 run against real production endpoints and are
what actually guard against that drift.

**The skills stay the weakest link.** Rewriting them fixes today's drift and does not prevent
tomorrow's. `.claude/skills/README.md` and the ADR pointer make the obligation visible; only an
analyzer would make it enforced, and that is deferred.

**`GetInstanceStatusEndpoint` changes shape.** Its `Data` field currently ships a stringified
`JObject`, which ADR-0027 forbids as a wire type. Changing it is a breaking change to an endpoint
that has exactly one caller — a test in this repository — so the cost is confined.

## Follow-on slices

1. **Definition catalog** — `IDefinitionStore`, immutable versioned definitions, four endpoints,
   ADR-0028.
2. **Runtime hosting and point reads** — dispatcher, launcher, lock, and definition resolution in
   `Shokunin.Host`; `EntityInstance` gains `DefinitionType` and `DefinitionVersion`.
3. **Command intake** — `commands` table, `202 Location: /v1/commands/{id}`, idempotency, ADR-0029.
4. **Query surface** — `IEntityQuery`, keyset paging, filters, both adapters.

Separately, `ROADMAP.md` is out of date. It states the service does not exist and that the
distributed lock belongs to the service; both were true before the statechart arc and neither is
true now. Rewriting it is not part of this slice but should not wait for slice 4.
