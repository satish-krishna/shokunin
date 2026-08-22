# 26. Step bodies are constructed DI-primary, with a fail-fast at `Load()` when neither DI nor a parameterless constructor can build the step

Status: accepted

## Context

Every JSON-declared step in a Shokunin workflow definition resolves to a step body type (`IStepTypeRegistry`) that workflow-core itself instantiates at runtime, not the loader.

Decompiling `WorkflowCore.Models.WorkflowStep.ConstructBody` shows exactly what it does: `serviceProvider.GetService(BodyType) ?? Activator.CreateInstance(BodyType)`, where the `Activator` fallback only ever succeeds for a type with a public parameterless constructor.

A real step usually needs to reach something outside the workflow — an HTTP client, a repository, a domain service — which means a constructor dependency, which means DI registration is the only path that can build it.

Before this decision was enforced structurally, a consumer who forgot to register such a step type in DI hit a specific, silent failure: `GetService` returned null, the parameterless `Activator` fallback then threw because the type has no parameterless constructor, the step body never got built, and the workflow instance was left sitting at `WorkflowStatus.Runnable` forever — no exception surfaced to the caller, no error logged anywhere a host would notice, just a workflow that never moves again.

That failure mode is exactly the class of silent stall this codebase treats as unacceptable (the same standing discipline behind the `maxRetries` cap of ADR-0009 and the unmatched-outcome fail-fast of ADR-0007) — it just had no fail-fast of its own yet.

## Decision

**Step construction is DI-primary: `ConstructBody` resolves `IServiceProvider.GetService(BodyType)` first, and only falls back to a public parameterless constructor when DI returns null.**

This is not a Shokunin mechanism to build or maintain — it is workflow-core's own `ConstructBody` behavior, used as-is (CLAUDE.md's one hard rule: never fork workflow-core, work through public extension points).

The host-side contract this decision imposes is registration: **register your concrete step types in DI** (`services.AddTransient<MyStep>()`) so a step with real dependencies is built by `GetService`, not by the Activator fallback.

A pure, dependency-free step may skip registration and ride the parameterless fallback — that is the convenience path for the trivial case, not the intended one.

**`ShokuninDefinitionLoader.Load()` validates step constructibility, fail-fast.** Each JSON-declared step type must be EITHER DI-registered OR have a public parameterless constructor, checked once at load time via a required `Microsoft.Extensions.DependencyInjection.IServiceProviderIsService` — the same interrogation surface `IServiceProvider.GetService` would eventually use, asked ahead of time instead of discovered by a stalled instance.

A step type that satisfies neither condition fails `Load()` immediately, naming the step's logical id and its resolved CLR type, rather than allowing a definition to load successfully and then silently strand every instance that reaches that step.

`IServiceProviderIsService` is not a bespoke Shokunin abstraction either — it is registered automatically by Microsoft's own `ServiceProvider`, so a DI-resolved loader needs no extra host wiring to get it; only a hand-constructed loader (as in isolated unit tests) needs to supply one explicitly.

This check is deliberately a structural gate at `Load()`, not a runtime retry or a documentation warning: a nullable/optional check here would let the silent-stall footgun reappear for any caller who forgot to register a dependency, exactly the failure mode this decision exists to close.

```mermaid
flowchart TD
    A["Load() reads a JSON step declaration"] --> B["Resolve step id to CLR type via IStepTypeRegistry"]
    B --> C{"IServiceProviderIsService.IsService(type)?"}
    C -- "yes: DI-registered" --> F["Definition loads; step accepted"]
    C -- "no" --> D{"Public parameterless constructor?"}
    D -- "yes" --> F
    D -- "no" --> E["Load() throws InvalidOperationException,\nnaming the step id and type"]
```

## Consequences

A misconfigured host discovers a missing DI registration at `Load()`, with the offending step id and type named in the exception, instead of discovering it as a workflow instance that never moves and never errors.

The cost is that `Load()` now requires an `IServiceProviderIsService`, so a hand-constructed `ShokuninDefinitionLoader` (outside DI, as in some unit tests) must supply one explicitly — trivial via `new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceProviderIsService>()` when nothing needs to resolve, but a small tax on the test-construction path that DI-resolving the loader in a real host does not pay.

This also means the loader's fail-fast check and workflow-core's actual runtime construction path can only ever diverge if `IServiceProviderIsService.IsService` and `IServiceProvider.GetService` disagree about what is resolvable — a coupling that rests on both coming from the same underlying `ServiceProvider`, which is exactly why the loader must be DI-resolved from the host's own container (see `NOTES.md`'s "Host integration" section) rather than constructed with a separately built provider.

## Enforced by

`DiConstructedStepTests` (`engine/tests/Shokunin.Workflows.Tests/DiConstructedStepTests.cs`) is the full-lifecycle proof of both halves of this decision.

`Load_fails_fast_when_a_step_type_has_only_a_constructor_dependency_and_is_not_DI_registered` is the fail-fast gate itself: a step type with a constructor dependency (`ProbedStep`, which deliberately has no parameterless constructor) and no DI registration makes `Load()` throw `InvalidOperationException` naming both the step id (`step-a`) and the type (`ProbedStep`), never a definition that loads successfully and stalls later.

`Load_succeeds_when_a_step_type_is_parameterless_constructible_even_if_not_DI_registered` is the negative control: a step type with a public parameterless constructor and no DI registration loads fine, proving the check does not over-reject the common, legitimate case of a dependency-free step riding the Activator fallback.

`Step_with_a_constructor_dependency_is_DI_constructed_through_the_loader` is the DI-primary construction proof end to end, against real Mongo persistence: `ProbedStep` has no parameterless constructor, so if `ConstructBody` had ever fallen back to `Activator`, construction itself would throw and the step could never run — the test's recording probe (`IExecutionProbe.Record`) being hit at all is only possible because `GetService(typeof(ProbedStep))` genuinely built the instance through DI, with its constructor dependency injected, and with the loader's per-instance `Inputs` (`Binder`/`InputPath`/`OutputPath`) applied correctly afterward (asserted via the persisted output landing at `outputPath`).
