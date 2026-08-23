# 27. The request pipeline contract

Status: accepted

## Context

The service (`service/`) gained its first HTTP surface: `GET /v1/instances/{id}`, a `POST /v1/__test/echo` test-support endpoint, health checks, OpenAPI, and a Scalar UI.

Before this decision there was no recorded rule for what an endpoint in a module is allowed to look like, so nothing stopped an endpoint from writing its own status codes, returning a domain type straight onto the wire, reading an actor from the request body, or publishing an unversioned route.

Every one of those mistakes is cheap to make once and expensive to unmake once a caller depends on it, so the design goal was to make the safe shape the only shape that compiles, wherever a compiler check can actually draw the line, and to say plainly where it cannot.

FastEndpoints ships its own versioning feature (`Version(1)`), which was evaluated and rejected before this ADR's rules were written: it renders as a *suffix* on the route (`/instances/{id}/v1`), and a `Version`-less endpoint defaults to serving an **unversioned bare route** rather than refusing to start.

That default-open behavior is precisely the mistake this ADR's route rule exists to catch — an endpoint an author forgot to version does not fail loudly, it just ships unversioned — so building on top of FastEndpoints' own mechanism would have inherited the bug this decision is trying to close, rather than closing it.

## Decision

**One endpoint is one class, in a module's `Transport` folder, with its request and response records declared beside it.** A module lives at `service/src/Shokunin.Modules.<Module>/`; an endpoint's file carries the endpoint class plus its `TRequest`/`TResponse` records in one place, so reading the endpoint tells the whole story of what crosses the wire for that route.

**`ResultEndpoint<TRequest, TResponse>` (`service/src/Shokunin.Web/ResultEndpoint.cs`) is the only place an `ErrorKind` becomes an HTTP status.** `SendResultAsync` maps `ErrorKind.NotFound` to 404, `ErrorKind.Validation` to 400, `ErrorKind.Conflict` to 409, and anything else to 500. No endpoint handler writes a status code or branches on an expected failure itself — it returns a `Result<T>` from the domain and lets this one mapping decide, so two endpoints cannot come to disagree about what a conflict looks like.

**Every route carries its own `/v{n}/` segment, and there is no global route prefix.** `Get("/v1/things/{id}")` is written in full on each endpoint, not composed from a shared base path. This is deliberate: a global prefix would make every endpoint move to `/v2/` together, when the real need is for one endpoint to move alone while its siblings stay on `/v1/`.

**Every response shape is ProblemDetails.** `FallbackExceptionHandler` (`service/src/Shokunin.Web/FallbackExceptionHandler.cs`) is the terminal handler for anything that is not an expected `Result` failure — it logs the exception against a correlation id and returns only that id, `Results.Problem` shaped, to the caller. `Program.cs` calls `builder.Services.AddProblemDetails()` and `app.UseFastEndpoints(c => c.Errors.UseProblemDetails())`, so FastEndpoints' own validation 400s, `ResultEndpoint`'s modeled 404/400/409s, and the fallback 500 all serialize through the same ProblemDetails contract. A caller writes one parser instead of three.

**Wire types are distinct from domain types.** A response is never `EntityInstance`, and never a `JObject` serialized to a string inside a field — `GetInstanceStatusEndpoint`'s `InstanceStatusResponse.Data` is a real `System.Text.Json.JsonElement?`, bridged once at the boundary from the Newtonsoft `JObject` workflow data (ADR-0003), rather than putting Newtonsoft on the wire path or forcing a caller to parse a string field twice.

**The actor comes from `ICurrentUser`, never from a request body.** `ICurrentUser.Actor` (`service/src/Shokunin.SharedKernel/ICurrentUser.cs`) is the only source an endpoint reads to attribute an action to a caller. Accepting an actor as a request field would let any caller claim to be anyone.

**Shape validation is a colocated `Validator<TRequest>`; business rules are modeled failures.** A `Validator<TRequest>` beside the request record (FluentValidation, via FastEndpoints) rejects malformed input before the handler runs and reaches the caller as a 400 through the same ProblemDetails path. A rule that depends on domain state — a duplicate, a missing referenced record — is never expressed as a validator; it is a modeled `Error` (`Error.NotFound`, `Error.Conflict`, `Error.Validation`) returned by the domain and mapped by `ResultEndpoint`.

**FastEndpoints' own `Version()` mechanism is rejected in favor of the route-literal rule above.** It renders the version as a route suffix rather than a leading segment, and — the deciding defect — an endpoint that omits it does not fail to start; it silently serves on the bare, unversioned route. A versioning scheme whose failure mode is "ships unversioned by default" does not close the mistake it exists to prevent; `SK0003`'s literal-prefix check does, because a missing or malformed version segment is a build error, not a runtime default.

## Consequences

Two of these rules are compiler errors rather than conventions, because a Roslyn analyzer can decide them from syntax and symbols alone with no hand-maintained list to fall out of date: whether a type derives from `ResultEndpoint`, and whether a route argument is a versioned string literal. The rest — wire-vs-domain separation, the actor source, and where validation lives — rest on review, and this ADR says so without dressing it up as enforced.

The dev-only actor header (`Security:AllowActorHeader`, `HeaderCurrentUser`) is a deliberate, temporary hole in the "actor from `ICurrentUser`" story: it lets `EchoEndpoint` demonstrate the seam over HTTP before real authentication exists. It is recorded as an open edge below, not folded into the decision as if it were permanent.

`service/tests/Shokunin.Modules.TestSupport`'s endpoints (`EchoEndpoint`, `ThrowingEndpoint`) obey this contract by hand, unchecked by the analyzer, because that project lives under `service/tests/` rather than `service/src/Shokunin.Modules.*`. That placement is itself a decision, not an oversight — see the open edges below.

## Enforced by

`SK0001` (`MustDeriveFromResultEndpoint`, `tools/analyzers/Shokunin.Analyzers/EndpointContractAnalyzer.cs`) fails the build when a concrete class in a `Shokunin.Modules.*` assembly implements FastEndpoints' `IEndpoint` without deriving from `ResultEndpoint<TRequest, TResponse>`. Proven by `Sk0001Tests` (`tools/analyzers/Shokunin.Analyzers.Tests/Sk0001Tests.cs`).

`SK0003` (`RouteMissingVersion`, same file) fails the build when a route argument passed to `Get`/`Post`/`Put`/`Patch`/`Delete`/`Routes` inside an endpoint's `Configure` is not a string literal beginning with `/v{digits}/`. A non-literal route argument also reports — the rule treats "cannot verify" as "failed", not as "passed by default", which is exactly the FastEndpoints-`Version()` failure mode this ADR rejected above. Proven by `Sk0003Tests` (`tools/analyzers/Shokunin.Analyzers.Tests/Sk0003Tests.cs`).

`SK0002` (`AnalyzerNotWired`, same file) is the analyzer's own liveness check: a compilation-end diagnostic that fires when a module assembly declares at least one endpoint but `ResultEndpoint` could not be resolved as a symbol, so `SK0001` had nothing to check against and would otherwise report a clean pass by finding nothing. Proven by `Sk0002Tests` (`tools/analyzers/Shokunin.Analyzers.Tests/Sk0002Tests.cs`).

All three diagnostics carry `WellKnownDiagnosticTags.NotConfigurable`, so `.editorconfig`, `NoWarn`, and `#pragma` cannot silence them — a rule a team can quietly disable is a convention, not a gate.

The ProblemDetails rule is enforced by `FallbackExceptionHandler` plus `AddProblemDetails()`/`c.Errors.UseProblemDetails()` in `service/src/Shokunin.Host/Program.cs`, and proven by `ErrorContractTests` (`service/tests/Shokunin.IntegrationTests/ErrorContractTests.cs`): a malformed instance id, a well-formed-but-unknown instance id, a validation failure, and an unhandled exception all come back `application/problem+json`, and the unhandled-exception case is asserted to carry a `correlationId` and to contain neither the original exception message nor a stack frame.

The wire-versus-domain rule, the actor rule, and the validation-placement rule are **enforced by review only**. An analyzer cannot draw the wire-versus-domain line without a hand-maintained list of "these types are domain, these are wire" that would rot the moment a new domain type is added and nobody remembers to list it — a list like that is a second copy of the type system that immediately falls out of sync with the first. The actor and validation-placement rules are conventions about *where* code is written, not about a type's shape, and Roslyn has no purchase on "did you read the caller from the right place" beyond the flow analysis a hand-maintained rule would again require.

## Open edges

**The dev actor header is a dated affordance, not a permanent design.** `Security:AllowActorHeader`, `HeaderCurrentUser` (`service/src/Shokunin.Host/Security/HeaderCurrentUser.cs`), and the corresponding `appsettings.Development.json` entry exist only so `EchoEndpoint` can demonstrate `ICurrentUser.Actor` being populated over HTTP before real authentication lands. All three are deleted when the authentication slice ships, and `AnonymousCurrentUser` remains the only implementation.

**`service/tests/Shokunin.Modules.TestSupport` is outside `SK0001`/`SK0003`'s reach, by design.** The analyzer's jurisdiction is assemblies whose name starts with `Shokunin.Modules.` and `TestSupport` matches that prefix, but it lives under `service/tests/`, not `service/src/`, and `Shokunin.Host` never references it — a deployed host cannot pull in `EchoEndpoint` or `ThrowingEndpoint` no matter what any project reference elsewhere does. That physical separation was judged worth more than closing the analyzer gap: keeping test-only endpoints one `ProjectReference` away from ever reaching the deployed host is a stronger guarantee than a compiler rule checking their shape would have been, and the two are not in tension — `TestSupport`'s endpoints still follow the contract, just unverified by `SK0001`/`SK0003`.

**`SK0003` can be defeated by a FastEndpoints route group.** `Group<T>()` prefixes a route without touching the literal, so `Get("/v1/x")` declared under a group becomes `/prefix/v1/x` at runtime and the version stops being the leading path segment, while `SK0003` still sees the unmodified literal and stays silent. Nothing in this codebase uses groups today, so the gap is recorded rather than closed.

**`ResultEndpoint`'s unexpected-status branch still discloses the modeled error message.** The `_ => 500` arm of its status mapping still calls `AddError(result.Error.Message)`, so an unexpected modeled error's message reaches the caller, unlike the adjacent unhandled-exception path where `FallbackExceptionHandler` discloses nothing but a correlation id. Every `Error.Message` today is author-written and `Error` has no `Unexpected` factory, so this branch is unreachable in practice — recorded rather than changed.

**`SK0003` cannot see an abstract endpoint base that lives in a different assembly.** The rule scans an endpoint type's own declaration and walks its base chain, stopping when a base type has no `DeclaringSyntaxReferences` — which is how it terminates cleanly at the FastEndpoints framework boundary. A base compiled into a referenced assembly is metadata-only and looks identical to that boundary, so a route literal declared on a shared abstract base in another `Shokunin.Modules.*` assembly is invisible to the compilation that subclasses it, and the defining assembly skips it too because `InspectType` returns early on `IsAbstract`. Shared endpoint machinery lives in `Shokunin.Web` rather than in a module assembly and no such base exists today, so this is recorded rather than closed. If a shared abstract endpoint base is ever introduced in a module assembly, put it in the same assembly as its concrete endpoints, or close the gap by resolving base routes through the semantic model instead of syntax.

**`SK0003` matches route methods by name across the whole endpoint type, so it can false-positive.** The rule scans every invocation in an endpoint type's declarations for the names `Get`, `Post`, `Put`, `Patch`, `Delete`, and `Routes`, without binding them to FastEndpoints' methods through the semantic model. An unrelated call inside the same type — `cache.Delete(key)` in a `HandleAsync`, for instance — will be treated as a route declaration and reported. This is the deliberate trade for closing the inherited-and-delegated route gaps that the narrower `Configure`-only scan left open: the rule fails closed, at build time, where a false negative would have shipped an unversioned route into the published contract. No such collision exists in the codebase today. If one appears, rename the colliding member or move it off the endpoint type rather than narrowing the scan.
