# Shokunin service

The deployable HTTP host that consumes the `Shokunin.Workflows`/`Shokunin.Statecharts` engine libraries under `engine/src/`. It is a modular monolith: each module under `service/src/Shokunin.Modules.*` owns its own domain, its own persistence port, and its own set of endpoints; the host at `service/src/Shokunin.Host` composes them.

## Running it

```
docker compose up -d
dotnet run --project service/src/Shokunin.Host
```

`docker compose up -d` starts the Postgres instance the host requires — `Program.cs` reads `Workflows:ConnectionString` and calls `EnsureCreated()` on the shared schema **before** `builder.Build()` runs, so the process cannot start at all without a reachable database. There is no in-memory or database-free way to boot this host.

Once running, the OpenAPI document is at `/swagger/v1/swagger.json` and an interactive Scalar UI is at `/scalar`.

## The request flow

```mermaid
flowchart LR
    A["HTTP request<br/>/v1/..."] --> B["Validator&lt;TRequest&gt;<br/>(shape validation)"]
    B -->|invalid| P["ProblemDetails 400"]
    B -->|valid| C["ResultEndpoint.HandleAsync<br/>calls a domain service or store"]
    C --> D{"Result&lt;T&gt;"}
    D -->|success| S["200 + mapped response"]
    D -->|Error.NotFound / Validation / Conflict| P
    C -.unhandled exception.-> E["FallbackExceptionHandler"]
    E --> P
```

A request enters at a versioned route (`/v1/...`), passes through its endpoint's colocated `Validator<TRequest>` for shape validation, then reaches a `ResultEndpoint<TRequest, TResponse>` handler that calls into a domain service or store and gets back a `Result<T>`. `ResultEndpoint.SendResultAsync` is the one place a `Result`'s `ErrorKind` becomes an HTTP status. Anything that is not an expected `Result` failure — a genuine fault — is caught by `FallbackExceptionHandler` and returned as a ProblemDetails 500 carrying only a correlation id, never exception detail. Every one of those paths — validation 400, modeled 404/400/409, unhandled 500 — serializes as the same ProblemDetails contract.

## Where endpoints live

One endpoint is one class, under `service/src/Shokunin.Modules.<Module>/Transport/`, with its request and response records declared in the same file. `service/src/Shokunin.Modules.Workflows/Transport/GetInstanceStatusEndpoint.cs` is the worked example.

## Versioning

Every route carries its own `/v{n}/` segment written out in full — `Get("/v1/instances/{id}")` — and there is deliberately no global route prefix. That means one endpoint can move to `/v2/` on its own, without moving every sibling endpoint with it. A route that is not a versioned string literal is a compiler error (`SK0003`), not a review comment.

## Read next

`docs/adr/0027-request-pipeline.md` records the full request-pipeline contract and what enforces each piece of it. `.claude/skills/create-endpoint/SKILL.md` walks through adding a new endpoint end to end.
