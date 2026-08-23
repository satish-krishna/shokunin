---
name: create-infrastructure
description: Use when adding a workflow step body, or another piece of engine-facing infrastructure, to a module in the Shokunin service. Documents DI-primary step construction, the loader's fail-fast, and how configuration should be bound.
---

# Create engine-facing infrastructure

Read `docs/adr/0026-di-primary-step-construction.md` and `NOTES.md`'s "Host integration" section first.

## Steps

1. Write the step body as a normal DI-constructed class. If it needs a dependency — an `IKataLauncher`, a store port, an `HttpClient` — take it as a constructor parameter, the same as any other service.
2. Register it as a **transient** in the module's `IModule.Register`. `service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs` is the worked example: `services.AddTransient<KataLaunchStep>();` alongside the others.
3. Map the step's logical JSON id to its CLR type in the module's `IStepTypeRegistry` dictionary, in the same `Register` method — `["kata-launch"] = typeof(KataLaunchStep)`. A JSON-declared step that has no entry here never resolves to a type at all.
4. Know the fallback, and do not rely on it for anything real. A step with a public parameterless constructor can skip DI registration and ride workflow-core's own `Activator.CreateInstance` fallback — that is the convenience path for a genuinely dependency-free step, not the intended path for one with real collaborators.
5. Trust the fail-fast, and do not try to route around it. `ShokuninDefinitionLoader.Load()` checks every JSON-declared step type against `IServiceProviderIsService` at load time — DI-registered or parameterless-constructible, or `Load()` throws immediately, naming the step's logical id and its resolved CLR type. Before this existed, a step that satisfied neither condition left a workflow instance sitting at `WorkflowStatus.Runnable` forever, with no exception and no log anywhere — the loader's job is to turn that into a boot-time error a host cannot miss.
6. Bind configuration through `services.AddOptions<TOptions>().BindConfiguration("Section")`, and read it lazily — inside the class that needs it, not eagerly at `Register` time — unless the composition root genuinely needs the value before `builder.Build()` runs (persistence connection strings are the one place that applies today, and `Program.cs`'s remarks explain why).
7. Never fork workflow-core to make any of this easier. If a capability cannot be reached through `IStepTypeRegistry`, DI registration, or another public extension point, that is a wall to surface and design around — stop and say so, rather than reaching into a decompiled internal.

## Finally

Run `dotnet test Shokunin.sln -maxcpucount:1`.
