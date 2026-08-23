# Shokunin.Web

The shared transport pieces every module's endpoints build on. Nothing module-specific belongs here — no `Shokunin.Modules.*` reference, no knowledge of a particular route or domain type. This project is infrastructure for endpoints, not an endpoint itself.

## `ResultEndpoint<TRequest, TResponse>`

The base class every module endpoint derives from (`SK0001` fails the build on any concrete `IEndpoint` in a `Shokunin.Modules.*` assembly that does not). It owns `SendResultAsync`, the single place a `Result<T>`'s `Error.Kind` becomes an HTTP status:

| `ErrorKind`         | HTTP status |
|----------------------|-------------|
| (success)             | 200         |
| `Validation`          | 400         |
| `NotFound`            | 404         |
| `Conflict`            | 409         |
| anything else / `Unexpected` | 500 |

An endpoint handler never writes a status code itself and never branches on an expected failure — it returns a `Result<T>` and lets this mapping decide. That is what keeps two endpoints from disagreeing about what a conflict looks like on the wire.

## `FallbackExceptionHandler`

The terminal `IExceptionHandler` for anything that reaches it, meaning anything that was **not** an expected `Result` failure — a genuine fault. It logs the exception with a correlation id (`HttpContext.TraceIdentifier`) and returns that id in a ProblemDetails 500, and nothing else: no message, no stack frame, no inner exception. To a caller you do not control, those details are a security finding, not a courtesy — the detail stays in the log, tied to the same correlation id a operator can search on.

## The rule for this project

If a change needs to know about a specific module, a specific domain type, or a specific route, it does not belong in `Shokunin.Web`. This project stays a small, stable base every module depends on — the moment it depends back on a module, the dependency graph has a cycle waiting to happen.
