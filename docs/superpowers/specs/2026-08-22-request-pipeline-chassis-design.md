# Request pipeline chassis and meta layer (Slice 0) — design

Date: 2026-08-22 · Status: proposed · Slice: 0 of 5 in the API surface arc

## Context

The service is about to grow a real HTTP surface. Four feature slices follow this one — a definition catalog, statechart runtime hosting with point reads, durable command intake, and an entity query surface. Roughly twenty endpoints in total.

Neither the request pipeline nor the meta layer is ready to receive them. Measured against the six moves in Part 3 of the webapi blueprint (`/e/Repos/blog/articles/dotnet-web-api-blueprint`), the service today has one and a half:

| Blueprint move | State in `service/` |
|---|---|
| Endpoint patterns (REPR, one class per request) | Present — `ResultEndpoint` and one endpoint follow it |
| Contracts and versioning | **Absent** — no version segment, no OpenAPI document, no explorer |
| Request validation | **Absent** — no validators anywhere |
| Results and modeled failure | Present — `Result`/`Error`/`ResultEndpoint` copied from jig |
| Exception handling (one error contract) | **Absent** — no `AddProblemDetails`, no fallback handler |
| Async and cancellation | Partial — tokens are threaded, no banned-API gate |

Part 8's meta layer is entirely absent, and in one place it is worse than absent. The three files under `.claude/skills/` are byte-identical copies of dotnet-jig's, and they are untracked — they exist in this working copy only, so a fresh clone gets nothing. Locally they are actively wrong. `create-endpoint` instructs an agent to read `docs/adr/0003-result-envelope.md` and `docs/adr/0005-ambient-caller.md`; in this repository those numbers belong to "JObject as workflow data" and "path binding: JSONPath/JMESPath, no LINQ". It directs output to `src/Modules/<Module>/Jig.Modules.<Module>/Transport/`, a path that does not exist here. It requires `Policies("<scope>")`, and this service has no authentication. It closes by running `bun run codegen`, which this repository does not have.

Part 8 names this exact failure as the cost of shipping skills: *a skill that drifts from the code teaches the wrong pattern with confidence.* The drift is realized. An agent invoking `create-endpoint` in this checkout reads two unrelated ADRs about path binding and then writes a file into another repository's directory layout.

There is no analyzer project, no CI workflow, and no generated client.

The ordering argument is the whole justification for this slice: the meta layer compounds. An analyzer written before twenty endpoints is a gate those endpoints pass through; written after, it is a migration. A codegen drift check added now fails the first slice that breaks a contract; added at the end, it produces one enormous diff nobody reads. Every hour spent here is repaid four times.

## Goals

1. A caller parses exactly one error contract across validation failures, modeled failures, and unexpected faults.
2. Every route carries its own version segment, so introducing `/v2` for one endpoint touches that endpoint only.
3. The API describes itself, is browsable, and emits a typed TypeScript client that CI proves has not drifted.
4. Identity reaches a module as an ambient abstraction, so the statechart transition log's actor field has one source and endpoints never read it from a request body.
5. The endpoint contract is enforced by a compiler error, not by review.
6. The repository's agent-facing artifacts describe this repository, and are committed.
7. Every gate above runs on every push without anyone remembering to run it.

## Non-goals

- **Authentication and authorization.** No JWT, no API key, no policies. Slice 0 lands only the `ICurrentUser` seam and its implementations. Porting jig's `Security/` folder is its own slice, after the feature slices, and ADR-0027 records it as a known open edge.
- **A layer-dependency analyzer.** Jig's `DR0001`/`DR0004` enforce module boundaries and a `.Contracts` convention. This repository has no `.Contracts` assemblies yet (though `ModuleDiscovery` already excludes them by name, anticipating them). The analyzer built here is scoped to the endpoint contract only; a layer analyzer is deferred until there is a layer map worth enforcing.
- **A banned-API analyzer for sync-over-async.** Named in Part 3's decision 6; not built here.
- **Any statechart or workflow behavior.** This slice adds no domain endpoint, no port, no table.

## Design

### 1. Versioning lives on the endpoint, not on the pipeline

**This diverges from blueprint Part 3 deliberately, and the divergence is the point.** Part 3 sets `c.Endpoints.RoutePrefix = "v1"` — one line, every route versioned. It is the cheaper thing to write and the more expensive thing to change: the day one endpoint needs `v2`, the global prefix has to come off and every route string in the service has to grow a literal, all in one commit, all at once. Versioning exists precisely so that endpoints can move independently, and a global prefix is the one mechanism that guarantees they cannot.

So each endpoint declares its own full route:

```csharp
public override void Configure()
{
    Get("/v1/instances/{id}");
    AllowAnonymous();
}
```

`v2` then becomes one endpoint class, one route literal, and the `v1` endpoint left running beside it for as long as callers need it. That is the shape versioning is for.

The cost is the one a global prefix was hiding: `"/v1"` is now repeated in every `Configure`, and the failure mode is someone forgetting it, shipping an unversioned route into the published contract. That hole is closed by `SK0003` in section 5 — a compiler error on any endpoint route literal without a version segment. The two changes are a pair; neither is complete alone.

**Verify before implementing:** FastEndpoints 8.2.0 ships its own versioning mechanism (`Version(n)` plus `VersioningOptions`). Its exact route-shaping and grouping behavior is not documented from memory here and must be read from the FastEndpoints documentation as the first implementation task. If it produces per-endpoint independence with the same route shape, prefer it over hand-written literals and adjust `SK0003` to check the attribute instead of the string. If it imposes a release-wide model, use the literals above. This is a genuine open question, not a formality.

Health check routes are mapped through `app.MapHealthChecks`, outside FastEndpoints, and stay unversioned at `/health/live`. An ops probe is not part of the published contract.

The one existing endpoint moves to `/v1/instances/{id}` and `TriageWorkflowTests` line 105 moves with it.

### 2. OpenAPI document and explorer

Add `FastEndpoints.Swagger` and `Scalar.AspNetCore` to `Directory.Packages.props`, matching the versions dotnet-jig pins (`8.2.0` and `2.16.18`), verified on nuget.org at implementation time rather than transcribed.

```csharp
builder.Services.AddFastEndpoints(...).SwaggerDocument(o =>
    o.DocumentSettings = s => { s.Title = "Shokunin API"; s.Version = "v1"; });
// ...
app.UseSwaggerGen();
app.MapScalarApiReference(o => o.WithOpenApiRoutePattern("/swagger/v1/swagger.json"));
```

The document is generated through FastEndpoints.Swagger rather than .NET's built-in OpenAPI package. Part 3 records the reason: the built-in package pulls a vulnerable `Microsoft.OpenApi` transitively, and generating through the endpoint framework keeps it out of the graph.

The existing `endpointAssemblies.Length > 0` guard in `Program.cs` stays; FastEndpoints 8.2.0 throws when it finds zero endpoint declarations, and the Swagger and Scalar registrations go inside the same guard.

### 3. One error contract

Three failure classes currently produce three different response shapes. After this slice they produce one.

```csharp
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<FallbackExceptionHandler>();
// ...
app.UseExceptionHandler();
app.UseFastEndpoints(c => c.Errors.UseProblemDetails());
```

`FallbackExceptionHandler` lands in `Shokunin.Web` beside `ResultEndpoint`, implementing `IExceptionHandler`: it logs the exception with `HttpContext.TraceIdentifier` as a correlation id and returns a 500 ProblemDetails carrying that id and nothing else. No exception message, no stack frame, no inner exception reaches the caller.

`ResultEndpoint`'s existing `ErrorKind` to status mapping is unchanged. `c.Errors.UseProblemDetails()` is what makes FastEndpoints render its own validation failures in the same shape, closing the last of the three.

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

`ICurrentUser` lands in `Shokunin.SharedKernel`, following jig's ADR-0005: a small shape, deliberately not `ClaimsPrincipal`, so HTTP and claims never reach a module.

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

This diverges from jig deliberately. Jig exposes `PseudoKey? UserId`, a Guid, because its Users module keys on one. Shokunin's consumer is `TransitionRecord.By`, a nullable string already carrying a prefixed form (`"user:pm"` in `HitlResumeTests`). Projecting a Guid and re-prefixing it at every call site would be a translation with no reader.

The host registers `AnonymousCurrentUser` — `IsAuthenticated: false`, `Actor: null`, empty scopes. Endpoints in later slices read `ICurrentUser.Actor` and never accept an actor from a request body, so swapping in a real implementation is one host registration and touches no endpoint.

**The consequence, stated plainly:** until authentication lands, every transition log entry written through the HTTP edge records `By = null`. An unauthenticated caller is unattributed. That is better than a body-supplied actor, which would produce an audit trail that looks trustworthy and is not.

**One accommodation for dogfooding.** Slices 2 and 3 are driven by hand over HTTP, and a transition log with no actor is hard to read. `HeaderCurrentUser` reads an `X-Shokunin-Actor` request header, and the host registers it *only* when `Security:AllowActorHeader` is `true`, a setting that defaults to `false` and is set in `appsettings.Development.json` alone. When the flag is off the implementation is not in the DI graph and the header cannot be read. Endpoints are unaffected either way. The cost is one config flag that must never be true in a deployed environment; mitigations and the fallback (drop it, accept `By = null`) are in **Costs and risks**.

### 5. `Shokunin.Analyzers` — the endpoint contract as a compiler error

A new `netstandard2.0` analyzer project at `tools/analyzers/Shokunin.Analyzers/`, modeled on jig's `Jig.Analyzers`: `EnforceExtendedAnalyzerRules`, `Microsoft.CodeAnalysis.CSharp` with `PrivateAssets="all"`, and `AnalyzerReleases.Shipped.md` / `Unshipped.md` release tracking.

Three rules, all `DiagnosticSeverity.Error` and all tagged `NotConfigurable`, so `.editorconfig`, `NoWarn`, and `#pragma` cannot switch them off — jig's ADR-0006 discipline: the severity lives in compiled code.

| Rule | Fires when |
|---|---|
| `SK0001` | A concrete type in a `Shokunin.Modules.*` assembly implements FastEndpoints' `IEndpoint` but does not derive from `ResultEndpoint<TRequest, TResponse>` |
| `SK0002` | Compilation end: the analyzer resolved no `ResultEndpoint` symbol in a compilation that declares endpoints — the check itself is broken |
| `SK0003` | An endpoint route literal in `Configure()` does not begin with a version segment matching `/v{n}/` |

`SK0001` is what makes section 3's claim structural rather than aspirational. Today nothing stops an endpoint deriving straight from `Endpoint<TRequest, TResponse>` and hand-writing status codes, which would silently opt out of the single error contract.

`SK0002` is jig's best idea, carried over. A check that reports success because it found nothing to check is paperwork. If the analyzer stops resolving `ResultEndpoint` — a rename, a moved assembly, a broken reference — the build fails rather than going quietly green.

`SK0003` is the counterweight to section 1. It only reaches literal route strings; a route built from a constant or interpolation cannot be checked, so those are reported by `SK0003` as well, with a message directing the author to a literal. Being unable to verify is treated as a failure, not a pass.

Explicitly **not** attempted: a rule that a response type is not a domain or engine type. The boundary between "wire type" and "domain type" is a judgment an analyzer cannot draw without a hand-maintained list that would rot. ADR-0027 records that rule as review-enforced and says so plainly rather than promising a gate that does not exist.

**Scoping.** The repository has a single root `Directory.Build.props` covering both `engine/` and `service/`. Attaching the analyzer there would run it against every engine project, which has no endpoints. A new `service/src/Directory.Build.props` (which inherits the root automatically) carries the analyzer `ProjectReference`, so the rules apply to service projects only.

**Tests.** Jig ships no analyzer tests. This slice adds `tools/analyzers/Shokunin.Analyzers.Tests` using `Microsoft.CodeAnalysis.CSharp.Analyzer.Testing.XUnit`, with a positive and a negative case per rule. A rule that cannot be switched off had better be right, and the analyzer is the one piece of this slice whose failure mode is a build nobody can unblock.

### 6. Generated client and the drift gate

The generated TypeScript client comes from `@openapi-codegen` rather than a hand-rolled emitter. Both packages verified present on npm at authoring time: `@openapi-codegen/cli` 3.1.0 and `@openapi-codegen/typescript` 11.1.0. Pin exact versions in `package.json` and commit the lockfile.

This is a deliberate divergence from Part 8, which hand-writes `tools/codegen/generate-client.ts`. The article's own reasoning — "a small hand-written codegen handles the shapes this API actually uses, not every construct the OpenAPI spec allows" — is a limitation accepted, not a benefit. A maintained package handles more of the spec and is not ours to fix.

The pipeline is two steps, and only the first is ours:

1. `tools/codegen/dump-spec.ts` — boot the built host, poll `/swagger/v1/swagger.json`, write `tools/codegen/openapi.json`, kill the process. Roughly 30 lines, modeled on jig's `dumpSpec()`, including its hard-won detail: run the built DLL directly rather than `dotnet run`, because `dotnet run` leaves a child process that survives `kill()` and locks the build output.
2. `openapi-codegen` against that file, emitting `clients/typescript/`.

`package.json` at the repository root with `codegen`, `@openapi-codegen/*`, `@commitlint/cli`, `@commitlint/config-conventional`, and `@types/bun`; plus `commitlint.config.js`. Bun as the runner, matching jig.

**The spec dump needs a database, and that is settled: give it one.** Jig's dump works because the Jig host boots with no external dependency. Shokunin's does not. `Program.cs` throws when `Workflows:ConnectionString` is absent, and calls `StatechartDbContext.EnsureCreated()` against Postgres before `WebApplicationBuilder.Build()`. Dumping the spec therefore requires a live Postgres, and the answer is to provide one rather than to teach the host a second way to boot:

- **Locally:** `docker compose up` before `bun run codegen`. The repository's existing `docker-compose.yml` already provides `postgres:16-alpine` on 5432, and `appsettings.Development.json` already points at it. Nothing new is added.
- **In CI:** a `postgres:16-alpine` service container on the `codegen-drift` job, with `Workflows__ConnectionString` set to it. That job already needs Docker.

The alternative — an `--export-openapi` argument that writes the document and exits before persistence wiring — was rejected. It adds a second boot path through the composition root, and the composition root is the most carefully ordered file in this repository: the eager pre-`Build()` config read, the `EnsureCreated()` placement, and the one-store invariant are each documented at length in `Program.cs` and `Shokunin.Host.csproj` precisely because getting the order wrong wires two backends into one host. Branching that file to serve a codegen script is the tail wagging the dog. The host keeps exactly one way to start.

The cost, stated: a developer running `bun run codegen` needs `docker compose up` first. That is already true for `dotnet run` against this service, so it adds no new step to the dev loop — `tools/README.md` and `service/README.md` both state it as a prerequisite.

### 7. CI

`.github/workflows/ci.yml`, on push to `main` and on every pull request. Three jobs, modeled on jig's:

- **build-test** — `dotnet build --configuration Release` (which runs the analyzers, so `SK0001` through `SK0003` are enforced here for free) then `dotnet test Shokunin.sln --configuration Release -maxcpucount:1`. **The `-maxcpucount:1` is not optional** — CLAUDE.md documents it as the actual fix for cross-project Mongo and Postgres contention, reproduced as 1 failure in 18 solution-wide runs without it. A CI workflow that omits it manufactures flakes. The integration tests use Testcontainers, so the runner needs Docker; `ubuntu-latest` has it.
- **codegen-drift** — a Postgres service container, `bun install --frozen-lockfile`, `bun run codegen`, then `git diff --exit-code clients/typescript tools/codegen/openapi.json`.
- **commit-lint** — pull requests only, `bunx commitlint` from the base sha to the head sha, against `commitlint.config.js` extending `@commitlint/config-conventional`.

Honest limit, in the article's own spirit: this workflow will be authored and its YAML validated, but a live green run cannot be demonstrated from this design document. Part 8's author shipped a commit-lint gate referencing a config package that was never installed, which would have failed red on every pull request. The first real pull request on this branch is the proof, and until it goes green the workflow is unverified.

### 8. Skills, rewritten and committed

`.claude/skills/create-endpoint`, `create-domain-service`, and `create-infrastructure` are rewritten rather than patched — each currently describes dotnet-jig, and diffing toward a correct file from a wrong one is slower and leaves residue — and then **committed**, which they never have been.

For `create-endpoint`, concretely:

- Read `docs/adr/0027-request-pipeline.md` first, not jig's 0003 and 0005.
- Emit into `service/src/Shokunin.Modules.<Module>/Transport/`.
- Derive from `ResultEndpoint<TRequest, TResponse>` — and note that `SK0001` makes this a build error, not a convention.
- Declare the full versioned route, `Get("/v1/...")`, enforced by `SK0003`.
- `AllowAnonymous()`; `Policies(...)` does not apply until the authentication slice lands.
- Read the actor from `ICurrentUser`, never from the request body.
- Add an integration test in `service/tests/Shokunin.IntegrationTests/` driven through `SkeletonAppFactory`, noting the environment-variable configuration constraint that factory documents.
- Run `dotnet test Shokunin.sln -maxcpucount:1`, then `bun run codegen`.

`create-domain-service` and `create-infrastructure` are rewritten against this repository's actual persistence shape: per-provider adapter libraries chosen at the composition root (ADR-0021), the domain-shaped port with a shared contract test run against every adapter (Part 5's pattern, already used by `TriageDecisionStoreContractTests`), and DI-constructed steps (ADR-0026).

### 9. ADR-0027 and READMEs

**ADR-0027: the request pipeline contract**, in `docs/adr/`, in this repository's Nygard format with an `## Enforced by` section recording:

- One endpoint is one class in a module's `Transport` folder, with its request and response records beside it.
- `ResultEndpoint<TRequest, TResponse>` is the only place an `ErrorKind` becomes an HTTP status. *Enforced by `SK0001`.*
- Every route carries its own `/v{n}/` segment; there is no global route prefix, so an endpoint can move to `v2` alone. *Enforced by `SK0003`.*
- The analyzer's own liveness. *Enforced by `SK0002`.*
- Every response shape — validation, modeled failure, unexpected fault — is ProblemDetails. *Enforced by `FallbackExceptionHandler` plus `c.Errors.UseProblemDetails()`, and by the integration tests in **Testing**.*
- Wire types are distinct from domain types; a response is never `EntityInstance` and never a stringified `JObject`. *Enforced by review only — stated as such, with the reason an analyzer cannot draw this line.*
- The actor comes from `ICurrentUser`, never a request body. *Enforced by review and the `create-endpoint` skill.*
- Shape validation is a colocated `Validator<TRequest>`; business rules are modeled failures. *Enforced by review.*
- The dev actor header is dated and deleted when the authentication slice lands.

Three READMEs:

- `service/README.md` — what the service is, how to run it (including `docker compose up`), how a request flows, where endpoints live, and pointers to ADR-0027 and the skills.
- `service/src/Shokunin.Web/README.md` — the shared transport pieces: `ResultEndpoint`, the error contract, `FallbackExceptionHandler`, and the rule that nothing module-specific belongs here.
- `tools/README.md` — the analyzer rules and the codegen pipeline, including why the spec dump needs a database.
- `.claude/skills/README.md` — what the three skills are for and the standing obligation to update them when ADR-0027 changes.

## Implementation order

The branch is large. Ordering it so each commit is independently reviewable, and so the gates exist before the code they govern:

1. Analyzer project, its tests, and `service/src/Directory.Build.props` — `SK0001`–`SK0003` red against the current tree.
2. Versioned route on the existing endpoint plus its typed response; analyzer goes green.
3. ProblemDetails, `FallbackExceptionHandler`, and their integration tests.
4. `ICurrentUser`, both implementations, `SecurityOptions`, and their tests.
5. Swagger document and Scalar.
6. `package.json`, spec dump, `openapi-codegen`, committed client.
7. `commitlint.config.js` and `.github/workflows/ci.yml`.
8. ADR-0027, the three rewritten skills, and the READMEs.

Steps 1 and 2 are deliberately adjacent: the analyzer is written against a tree it fails, which is the only way to know it works.

## Files touched

**New**

- `tools/analyzers/Shokunin.Analyzers/` — csproj, `EndpointContractAnalyzer.cs`, `AnalyzerReleases.Shipped.md`, `AnalyzerReleases.Unshipped.md`
- `tools/analyzers/Shokunin.Analyzers.Tests/`
- `tools/codegen/dump-spec.ts`, `tools/codegen/openapi.json` (generated, committed)
- `tools/README.md`
- `clients/typescript/` (generated, committed)
- `package.json`, `bun.lock`, `openapi-codegen.config.ts`, `commitlint.config.js`
- `.github/workflows/ci.yml`
- `service/src/Directory.Build.props`
- `service/src/Shokunin.Web/FallbackExceptionHandler.cs`
- `service/src/Shokunin.SharedKernel/ICurrentUser.cs`
- `service/src/Shokunin.Host/Security/AnonymousCurrentUser.cs`, `HeaderCurrentUser.cs`, `SecurityOptions.cs`
- `docs/adr/0027-request-pipeline.md`
- `service/README.md`, `service/src/Shokunin.Web/README.md`, `.claude/skills/README.md`

**Rewritten and committed for the first time**

- `.claude/skills/create-endpoint/SKILL.md`, `create-domain-service/SKILL.md`, `create-infrastructure/SKILL.md`

**Modified**

- `Shokunin.sln` — the analyzer project and its test project
- `Directory.Packages.props` — `FastEndpoints.Swagger`, `Scalar.AspNetCore`, `Microsoft.CodeAnalysis.CSharp`, the analyzer testing packages
- `.gitignore` — `node_modules/`
- `service/src/Shokunin.Web/Shokunin.Web.csproj` — the two new package references
- `service/src/Shokunin.Host/Program.cs` — Swagger, Scalar, ProblemDetails, exception handler, `ICurrentUser` registration
- `service/src/Shokunin.Host/appsettings.Development.json` — `Security:AllowActorHeader: true`
- `service/src/Shokunin.Modules.Workflows/Transport/GetInstanceStatusEndpoint.cs` — versioned route and a typed response instead of a stringified `JObject`
- `service/tests/Shokunin.IntegrationTests/TriageWorkflowTests.cs` — the versioned route
- `CLAUDE.md` — a pointer to ADR-0027 and the codegen prerequisite

## Testing

TDD applies; each behavior gets a failing test first. Pipeline behaviors are integration tests through `SkeletonAppFactory`, asserting observable HTTP behavior rather than registration state — consistent with this repository's standing rule that safety-critical claims are proven by behavior, because a green suite here has shipped a fake-green before.

**Analyzer** (unit, `Microsoft.CodeAnalysis.CSharp.Analyzer.Testing.XUnit`): per rule, one source that must report and one that must not. `SK0003` additionally covers a non-literal route, which must report.

**Pipeline** (integration):

1. **Versioning.** `GET /v1/instances/{id}` returns 200 for a known instance; `GET /instances/{id}` returns 404. The second assertion proves the version segment is real rather than additive.
2. **Unknown instance is ProblemDetails 404.** Content type `application/problem+json`, body parses as ProblemDetails.
3. **Validation failure is the same shape.** A test-only endpoint in the integration test assembly with a `Validator<TRequest>` returns 400 as `application/problem+json`.
4. **Unexpected fault leaks nothing.** A test-only endpoint that throws returns 500 as ProblemDetails with a `correlationId` extension, and the body contains neither the exception message nor the word `Exception`.
5. **Document and explorer.** `GET /swagger/v1/swagger.json` returns 200 and valid JSON listing the `/v1/instances/{id}` path.
6. **The actor seam.** With `Security:AllowActorHeader` false (the default), an `X-Shokunin-Actor` header is ignored and `ICurrentUser.Actor` resolves null; with it true, the value is returned. Asserted through a test-only endpoint that echoes `ICurrentUser.Actor`.
7. **Boot still succeeds.** `BootSmokeTests` and `TriageWorkflowTests` stay green, which also proves `ValidateOnBuild`/`ValidateScopes` pass with the new registrations.

Test-only endpoints (3, 4, 6) live in the integration test assembly and reach the host only through `SkeletonAppFactory` overriding the FastEndpoints assembly list, never a production code path. Note that test-only endpoints in `Shokunin.IntegrationTests` are outside the `Shokunin.Modules.*` naming `SK0001` keys on, so they are not subject to it; that is intentional, and it is also the reason tests 1, 2, 5, and 7 run against the real production endpoint — they are what guards the factory's assembly override from drifting away from `Program.cs`.

**Codegen** — the drift check is the test. It is not asserted from C#.

Run with `dotnet test Shokunin.sln -maxcpucount:1`.

## Costs and risks

**This slice is now roughly three times its original size.** Chassis, plus a JavaScript toolchain in a .NET repository, plus an analyzer project with its own test project, plus CI. That is accepted deliberately: the meta layer compounds across four slices and twenty endpoints, and retrofitting an analyzer or a drift gate afterward is a migration rather than a gate. The mitigation is the **Implementation order** above — eight commits, each reviewable alone.

**A JavaScript toolchain enters a .NET repository.** `package.json`, `bun.lock`, `node_modules/`, and a Bun dependency for anyone running codegen. Jig carries the same cost and it is the only sane way to emit TypeScript.

**Codegen requires Postgres.** Documented at length in section 6. If the review prefers option (b), the change is confined to `Program.cs` and `dump-spec.ts`.

**The analyzer can block the build in a way nobody can override.** `NotConfigurable` is the point and also the hazard: a false positive cannot be suppressed with `#pragma` and has to be fixed in the analyzer. That is why this slice adds analyzer tests jig does not have.

**`SK0003` reports non-literal routes as failures.** A legitimate case — a route composed from a shared constant — would be rejected. Accepted: literal routes are greppable, and grep is how anyone finds out which versions exist.

**The dev actor header is a real footgun.** A config flag that must never be true in a deployed environment is exactly the kind of thing that ends up true in one. Mitigations: default false, set only in `appsettings.Development.json`, the implementation absent from the DI graph when off, a dated deletion note in ADR-0027. If reviewers judge that insufficient, drop it and accept `By = null` during dogfooding.

**Per-endpoint version literals are more typing than a prefix.** That is the trade being made knowingly, and `SK0003` is what makes it safe.

**CI is unproven until the first pull request.** Stated in section 7.

**`GetInstanceStatusEndpoint` changes shape.** Its `Data` field ships a stringified `JObject`, which ADR-0027 forbids as a wire type. One caller, a test in this repository.

## Follow-on slices

1. **Definition catalog** — `IDefinitionStore`, immutable versioned definitions, four endpoints, ADR-0028.
2. **Runtime hosting and point reads** — dispatcher, launcher, lock, and definition resolution in `Shokunin.Host`; `EntityInstance` gains `DefinitionType` and `DefinitionVersion`.
3. **Command intake** — `commands` table, `202 Location: /v1/commands/{id}`, idempotency, ADR-0029.
4. **Query surface** — `IEntityQuery`, keyset paging, filters, both adapters.

Then authentication: port jig's `Security/` folder, flip `ICurrentUser` to the real implementation, add `Policies(...)` to every endpoint, and delete the dev actor header.

Separately, `ROADMAP.md` is out of date. It states the service does not exist and that the distributed lock belongs to the service; both were true before the statechart arc and neither is true now. Rewriting it is not part of this slice but should not wait for slice 4.
