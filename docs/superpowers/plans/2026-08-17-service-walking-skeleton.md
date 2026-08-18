# Switchyard Service Walking Skeleton — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Stand up the `Switchyard` service as a minimal dotnet-jig-shaped modular monolith that consumes `Switchyard.Workflows` as a module and runs the toy "call an API, write a record" workflow end to end against real Mongo, proving the library's host-integration contract survives inside the chassis.

**Architecture:** A new `service/` subtree in this repository holds a stripped composition root (`Switchyard.Host`), the shared primitives (`Switchyard.SharedKernel`), the transport base (`Switchyard.Web`), and one module (`Switchyard.Modules.Workflows`) that wires workflow-core plus the library exactly as `NOTES.md` prescribes. Both the library and the service live in the existing root `Switchyard.sln`; the service references the library by project reference, never the reverse.

**Tech Stack:** .NET 10, workflow-core 3.14.0 + WorkflowCore.Persistence.MongoDB 3.14.0, MongoDB.Driver 3.4.0, FastEndpoints 8.2.0, Newtonsoft.Json 13.0.3 (the library's `JObject` data model), xUnit 2.7.0 + FluentAssertions 6.12.0 + EphemeralMongo 3.0.0 + Microsoft.AspNetCore.Mvc.Testing 10.0.10.

**Spec:** `docs/superpowers/specs/2026-08-17-service-walking-skeleton-design.md`

## Global Constraints

Every task inherits these. Values are exact.

- **Shared build props live in root `Directory.Build.props`** (`net10.0`, `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`, `<LangVersion>latest</LangVersion>`), so each project file carries only what is project-specific: its SDK, test flags, `FrameworkReference`, and `ProjectReference`s. **Central package management is on** via root `Directory.Packages.props` (`<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>`): every `PackageReference` is versionless, and each version is pinned exactly once as a `<PackageVersion>`. Task 0 introduces both files and migrates the existing library and test projects onto them.
- **US English only** in all code, comments, and docs. No exceptions.
- **Single solution.** All new projects are added to the existing root `Switchyard.sln`. Do not create a second `.sln`.
- **The reference arrow points service → library, only ever.** `Switchyard.Workflows` gains no reference to anything under `service/`, and no hosting/UI/product dependency. This is a review discipline; there is no machine gate.
- **Never fork workflow-core.** All wiring goes through the public API, exactly as the library's own tests do (`ParallelMongoPersistenceTests.BuildHost`, `DiConstructedStepTests.BuildHost` are the golden reference).
- **Mongo tests require a single-node replica set.** WorkflowCore.Persistence.MongoDB uses transactions, which need `new MongoRunnerOptions { UseSingleNodeReplicaSet = true }`. A plain mongod fails.
- **The service test project MUST ship `xunit.runner.json` with `parallelizeAssembly: false` and `parallelizeTestCollections: false`.** Both it and the library's Mongo tests run under one `dotnet test Switchyard.sln`; without this, two `mongod` fleets contend and flake.
- **Verify before claiming done.** Run the stated command, read the output, and only then check the box (superpowers:verification-before-completion).

## File Structure

```
Directory.Build.props                    (new, root) shared TFM/Nullable/ImplicitUsings/LangVersion
Directory.Packages.props                 (new, root) ManagePackageVersionsCentrally + all PackageVersions
service/
  src/
    Switchyard.SharedKernel/
      Switchyard.SharedKernel.csproj
      IModule.cs                         module self-registration contract (2-arg)
      Result.cs                          Result<T> envelope
      Error.cs                           Error + ErrorKind
    Switchyard.Web/
      Switchyard.Web.csproj
      ResultEndpoint.cs                  Result -> HTTP status mapping base
    Switchyard.Host/
      Switchyard.Host.csproj             Microsoft.NET.Sdk.Web
      Program.cs                         composition root; partial Program for tests
      ModuleDiscovery.cs                 reflects Switchyard.Modules.* assemblies
    Switchyard.Modules.Workflows/
      Switchyard.Modules.Workflows.csproj  -> ProjectReference Switchyard.Workflows
      WorkflowsModule.cs                 IModule: AddWorkflow + library contract wiring
      WorkflowsOptions.cs                bound from "Workflows" config section
      WorkflowsInitializer.cs            IHostedService: EnsureRegistered, register def, host.Start
      toy-workflow.json                  embedded resource: the toy definition
      Domain/
        ToyRecord.cs
        IToyRecordStore.cs
      Infrastructure/
        MongoToyRecordStore.cs
        CallApiStep.cs                   SchemaStep<JObject, ApiResult>
        WriteRecordStep.cs               SchemaStep<WriteRecordIn, Unit>
      Transport/
        StartInstanceEndpoint.cs         POST /instances
        GetInstanceStatusEndpoint.cs     GET  /instances/{id}
  tests/
    Switchyard.IntegrationTests/
      Switchyard.IntegrationTests.csproj
      xunit.runner.json                  parallelize false/false
      SkeletonAppFactory.cs              WebApplicationFactory + EphemeralMongo + config
      BootSmokeTests.cs                  Task 1 & 2 boot proofs
      ToyRecordStoreTests.cs             Task 3 store round-trip
      WalkingSkeletonTests.cs            Task 4 end-to-end proof
```

Note: this refines the spec's tentative `Switchyard.Modules.Workflows.Tests` name to a single `Switchyard.IntegrationTests` project, because every test here drives the module through the booted `Switchyard.Host` (`WebApplicationFactory<Program>`), and the store round-trip belongs alongside them against the same EphemeralMongo fixture.

---

### Task 0: Introduce Directory.Build.props and central package management

Before adding eight new project files, lift the shared build properties and every package version out of the individual csprojs into two root files, and migrate the existing library and test projects onto them. Done first so every project created afterward is born clean. This touches working, tested code — the deliverable is that the full existing suite stays green.

**Files:**
- Create: `Directory.Build.props`
- Create: `Directory.Packages.props`
- Modify: `src/Switchyard.Workflows/Switchyard.Workflows.csproj`
- Modify: `src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj`
- Modify: `src/Switchyard.Workflows.SerializationTests/Switchyard.Workflows.SerializationTests.csproj`

**Interfaces:**
- Produces: a repo where `<PackageReference Include="X" />` is versionless everywhere and every version lives in `Directory.Packages.props`; shared TFM/Nullable/ImplicitUsings/LangVersion in `Directory.Build.props`.

- [ ] **Step 1: Create Directory.Build.props**

`Directory.Build.props`:

```xml
<Project>
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
```

- [ ] **Step 2: Create Directory.Packages.props**

Every version currently pinned across the three existing csprojs, plus the service/test packages the later tasks add. (Confirmed complete: `Switchyard.Workflows.SerializationTests` uses the same package set as `Switchyard.Workflows.Tests`, so it introduces no new versions.)

```xml
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
    <!-- Library -->
    <PackageVersion Include="JmesPath.Net" Version="1.0.304" />
    <PackageVersion Include="Microsoft.Extensions.DependencyInjection.Abstractions" Version="9.0.0" />
    <PackageVersion Include="Microsoft.Extensions.Configuration.Abstractions" Version="9.0.0" />
    <PackageVersion Include="NJsonSchema" Version="11.6.1" />
    <PackageVersion Include="NJsonSchema.NewtonsoftJson" Version="11.6.1" />
    <PackageVersion Include="WorkflowCore" Version="3.14.0" />
    <PackageVersion Include="WorkflowCore.Persistence.MongoDB" Version="3.14.0" />
    <PackageVersion Include="MongoDB.Driver" Version="3.4.0" />
    <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
    <!-- Service -->
    <PackageVersion Include="FastEndpoints" Version="8.2.0" />
    <PackageVersion Include="Microsoft.Extensions.Http" Version="9.0.0" />
    <!-- Tests -->
    <PackageVersion Include="Microsoft.NET.Test.Sdk" Version="17.9.0" />
    <PackageVersion Include="xunit" Version="2.7.0" />
    <PackageVersion Include="xunit.runner.visualstudio" Version="2.5.4" />
    <PackageVersion Include="FluentAssertions" Version="6.12.0" />
    <PackageVersion Include="EphemeralMongo" Version="3.0.0" />
    <PackageVersion Include="Microsoft.Extensions.DependencyInjection" Version="9.0.0" />
    <PackageVersion Include="Microsoft.Extensions.Logging" Version="9.0.0" />
    <PackageVersion Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.10" />
  </ItemGroup>
</Project>
```

- [ ] **Step 3: Migrate the three existing csprojs**

In each of the three existing csprojs: delete the four shared `PropertyGroup` lines now supplied by `Directory.Build.props` (`<TargetFramework>`, `<LangVersion>`, `<Nullable>`, `<ImplicitUsings>`), and strip `Version="..."` from every `<PackageReference>`. Keep everything else (the test projects keep `<IsPackable>false</IsPackable>` and `<IsTestProject>true</IsTestProject>`; all `ProjectReference`s and the `xunit.runner.json` `None` item stay).

For example, `src/Switchyard.Workflows/Switchyard.Workflows.csproj` becomes:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <PackageReference Include="JmesPath.Net" />
    <PackageReference Include="Microsoft.Extensions.DependencyInjection.Abstractions" />
    <PackageReference Include="NJsonSchema" />
    <PackageReference Include="NJsonSchema.NewtonsoftJson" />
    <PackageReference Include="WorkflowCore" />
    <PackageReference Include="WorkflowCore.Persistence.MongoDB" />
    <PackageReference Include="MongoDB.Driver" />
    <PackageReference Include="Newtonsoft.Json" />
  </ItemGroup>
</Project>
```

Apply the same transformation (drop shared props, drop versions) to the two test csprojs.

- [ ] **Step 4: Verify the existing suite still passes on the new machinery**

Run: `dotnet test Switchyard.sln`
Expected: PASS — the full existing library suite, unchanged in behavior, now building against `Directory.Build.props` + central versions. A `NU1008` error ("versionless PackageReference … central management") means a `Version=` was left behind on some `PackageReference`; an `MSB` restore error naming a package means its `<PackageVersion>` is missing from `Directory.Packages.props`.

- [ ] **Step 5: Commit**

```bash
git add Directory.Build.props Directory.Packages.props src/
git commit -m "build: Directory.Build.props + central package management (Task 0)"
```

---

### Task 1: Minimal chassis that boots

Stand up `SharedKernel`, `Web`, and `Host` as the smallest FastEndpoints app that discovers modules and answers a liveness probe. No Workflows module yet, so no Mongo yet.

**Files:**
- Create: `service/src/Switchyard.SharedKernel/Switchyard.SharedKernel.csproj`
- Create: `service/src/Switchyard.SharedKernel/IModule.cs`
- Create: `service/src/Switchyard.SharedKernel/Result.cs`
- Create: `service/src/Switchyard.SharedKernel/Error.cs`
- Create: `service/src/Switchyard.Web/Switchyard.Web.csproj`
- Create: `service/src/Switchyard.Web/ResultEndpoint.cs`
- Create: `service/src/Switchyard.Host/Switchyard.Host.csproj`
- Create: `service/src/Switchyard.Host/ModuleDiscovery.cs`
- Create: `service/src/Switchyard.Host/Program.cs`
- Create: `service/tests/Switchyard.IntegrationTests/Switchyard.IntegrationTests.csproj`
- Create: `service/tests/Switchyard.IntegrationTests/xunit.runner.json`
- Create: `service/tests/Switchyard.IntegrationTests/BootSmokeTests.cs`
- Modify: `Switchyard.sln` (add the four new projects)

**Interfaces:**
- Produces: `Switchyard.SharedKernel.IModule` with `void Register(IServiceCollection services, IConfiguration configuration)`; `Result<T>` with `.IsSuccess`, `.Value`, `.Error`, `Result<T>.Success(T)`, `Result<T>.Failure(Error)`, implicit `T`→`Result<T>` and `Error`→`Result<T>`; `Error` with `.Kind`, `.Message`, `Error.NotFound(string)`, `Error.Validation(string)`, `Error.Conflict(string)`; `ErrorKind { Validation, NotFound, Conflict, Unexpected }`; `Switchyard.Web.ResultEndpoint<TRequest,TResponse>` with `protected Task SendResultAsync<T>(Result<T>, Func<T,TResponse>, CancellationToken)`; `public partial class Program`.

> **Design note — why `IModule.Register` takes `IConfiguration` (a deliberate deviation from dotnet-jig's one-arg `IModule`):** the Workflows module (Task 2) must call `options.UseMongoDB(connectionString, databaseName)`, and workflow-core's `UseMongoDB` needs the literal strings at registration time — there is no lazy/factory overload. jig's modules avoid this by binding options inside runtime factories, which does not work for an eager registration API. So this chassis passes `builder.Configuration` into each module.

- [ ] **Step 1: Create the four project files**

`service/src/Switchyard.SharedKernel/Switchyard.SharedKernel.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <PackageReference Include="Microsoft.Extensions.DependencyInjection.Abstractions" />
    <PackageReference Include="Microsoft.Extensions.Configuration.Abstractions" />
  </ItemGroup>
</Project>
```

`service/src/Switchyard.Web/Switchyard.Web.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <PackageReference Include="FastEndpoints" />
    <ProjectReference Include="..\Switchyard.SharedKernel\Switchyard.SharedKernel.csproj" />
  </ItemGroup>
</Project>
```

`service/src/Switchyard.Host/Switchyard.Host.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <ItemGroup>
    <PackageReference Include="FastEndpoints" />
    <ProjectReference Include="..\Switchyard.SharedKernel\Switchyard.SharedKernel.csproj" />
    <ProjectReference Include="..\Switchyard.Web\Switchyard.Web.csproj" />
  </ItemGroup>
</Project>
```

`service/tests/Switchyard.IntegrationTests/Switchyard.IntegrationTests.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" />
    <PackageReference Include="xunit" />
    <PackageReference Include="xunit.runner.visualstudio" />
    <PackageReference Include="FluentAssertions" />
    <PackageReference Include="EphemeralMongo" />
    <PackageReference Include="MongoDB.Driver" />
    <PackageReference Include="Newtonsoft.Json" />
    <PackageReference Include="Microsoft.AspNetCore.Mvc.Testing" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="..\..\src\Switchyard.Host\Switchyard.Host.csproj" />
    <ProjectReference Include="..\..\src\Switchyard.Modules.Workflows\Switchyard.Modules.Workflows.csproj" />
  </ItemGroup>
  <ItemGroup>
    <None Update="xunit.runner.json">
      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
    </None>
  </ItemGroup>
</Project>
```

> The `Switchyard.Modules.Workflows` ProjectReference above does not exist until Task 2. For Task 1, omit that one line and add it back in Task 2 Step 1. Everything else in this csproj is final.

`service/tests/Switchyard.IntegrationTests/xunit.runner.json`:

```json
{
  "$schema": "https://xunit.net/schema/current/xunit.runner.schema.json",
  "parallelizeAssembly": false,
  "parallelizeTestCollections": false
}
```

- [ ] **Step 2: Write the SharedKernel primitives**

`IModule.cs`:

```csharp
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Switchyard.SharedKernel;

/// <summary>A module registers its own internals. The host discovers modules by reflection and
/// calls Register on each, so it never learns what is inside them. Configuration is passed in
/// because a module (Workflows) needs connection settings at registration time for an eager
/// third-party registration API (workflow-core's UseMongoDB), which has no lazy overload.</summary>
public interface IModule
{
    void Register(IServiceCollection services, IConfiguration configuration);
}
```

`Result.cs`:

```csharp
namespace Switchyard.SharedKernel;

public readonly struct Result<T>
{
    public bool IsSuccess { get; }
    public T? Value { get; }
    public Error? Error { get; }

    private Result(bool ok, T? value, Error? error)
    {
        IsSuccess = ok;
        Value = value;
        Error = error;
    }

    public static Result<T> Success(T value) => new(true, value, null);
    public static Result<T> Failure(Error error) => new(false, default, error);

    public static implicit operator Result<T>(T value) => Success(value);
    public static implicit operator Result<T>(Error error) => Failure(error);
}
```

`Error.cs`:

```csharp
namespace Switchyard.SharedKernel;

public enum ErrorKind { Validation, NotFound, Conflict, Unexpected }

public sealed record Error(string Code, string Message, ErrorKind Kind)
{
    public static Error NotFound(string message) => new("not_found", message, ErrorKind.NotFound);
    public static Error Conflict(string message) => new("conflict", message, ErrorKind.Conflict);
    public static Error Validation(string message) => new("validation", message, ErrorKind.Validation);
}
```

- [ ] **Step 3: Write the ResultEndpoint base**

`ResultEndpoint.cs`:

```csharp
using FastEndpoints;
using Switchyard.SharedKernel;

namespace Switchyard.Web;

/// <summary>Base endpoint that turns a Result envelope into a transport response: success sends the
/// mapped body, failure maps the error kind to an HTTP status. One place, so no endpoint invents its
/// own status handling.</summary>
public abstract class ResultEndpoint<TRequest, TResponse> : Endpoint<TRequest, TResponse>
    where TRequest : notnull
{
    protected async Task SendResultAsync<T>(Result<T> result, Func<T, TResponse> map, CancellationToken ct)
    {
        if (result.IsSuccess)
        {
            await Send.OkAsync(map(result.Value!), ct);
            return;
        }

        var status = result.Error!.Kind switch
        {
            ErrorKind.NotFound => 404,
            ErrorKind.Validation => 400,
            ErrorKind.Conflict => 409,
            _ => 500,
        };
        AddError(result.Error.Message);
        await Send.ErrorsAsync(status, ct);
    }
}
```

- [ ] **Step 4: Write ModuleDiscovery and Program**

`ModuleDiscovery.cs`:

```csharp
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyModel;
using Switchyard.SharedKernel;

namespace Switchyard.Host;

internal static class ModuleDiscovery
{
    public static Assembly[] DiscoverAndRegister(IServiceCollection services, IConfiguration configuration)
    {
        var moduleAssemblies = DependencyContext.Default!.RuntimeLibraries
            .Where(l => l.Name.StartsWith("Switchyard.Modules.", StringComparison.Ordinal)
                        && !l.Name.EndsWith(".Contracts", StringComparison.Ordinal))
            .Select(l => Assembly.Load(new AssemblyName(l.Name)))
            .Distinct()
            .ToArray();

        foreach (var assembly in moduleAssemblies)
            foreach (var moduleType in assembly.GetTypes()
                         .Where(t => typeof(IModule).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false }))
                ((IModule)Activator.CreateInstance(moduleType)!).Register(services, configuration);

        return moduleAssemblies;
    }
}
```

`Program.cs`:

```csharp
using FastEndpoints;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Switchyard.Host;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseDefaultServiceProvider((_, options) =>
{
    options.ValidateScopes = true;
    options.ValidateOnBuild = true;
});

var moduleAssemblies = ModuleDiscovery.DiscoverAndRegister(builder.Services, builder.Configuration);

builder.Services.AddFastEndpoints(o =>
{
    o.DisableAutoDiscovery = true;
    o.Assemblies = moduleAssemblies;
});

builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);

var app = builder.Build();
app.UseFastEndpoints();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") });
app.Run();

// Exposed so the integration tests can drive the host through WebApplicationFactory.
public partial class Program;
```

> `DependencyContext.Default` can be null when the module assembly is only a transitive/reference dependency the runtime trimmed. Because `Switchyard.IntegrationTests` references `Switchyard.Modules.Workflows` directly (Task 1 Step 1 csproj), and `Switchyard.Host` references it too from Task 2, the module lands in `deps.json` and is discoverable. If discovery ever returns empty, that reference is the first thing to check.

- [ ] **Step 5: Write the boot smoke test**

`BootSmokeTests.cs`:

```csharp
using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Switchyard.IntegrationTests;

public class BootSmokeTests
{
    [Fact]
    public async Task Host_boots_and_answers_liveness()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
```

- [ ] **Step 6: Add all four projects to the solution**

```bash
dotnet sln Switchyard.sln add \
  service/src/Switchyard.SharedKernel/Switchyard.SharedKernel.csproj \
  service/src/Switchyard.Web/Switchyard.Web.csproj \
  service/src/Switchyard.Host/Switchyard.Host.csproj \
  service/tests/Switchyard.IntegrationTests/Switchyard.IntegrationTests.csproj
```

- [ ] **Step 7: Run the smoke test to verify it passes**

Run: `dotnet test Switchyard.sln --filter "FullyQualifiedName~BootSmokeTests"`
Expected: PASS (1 test). If FastEndpoints complains about no endpoint assemblies, confirm `o.Assemblies = moduleAssemblies` is set and that the health check maps outside FastEndpoints.

- [ ] **Step 8: Commit**

```bash
git add service/ Switchyard.sln
git commit -m "feat: minimal Switchyard service chassis that boots (Task 1)"
```

---

### Task 2: Workflows module wired into the host against Mongo

Add the module that transcribes `NOTES.md`'s host-integration contract: `AddWorkflow(UseMongoDB)`, the four library registries, the DI-resolved loader, the enforcer, and an initializer hosted service that starts the workflow-core host. No steps or definition yet — this task proves the wiring boots under jig's `ValidateOnBuild`/`ValidateScopes` against a real (ephemeral) Mongo.

**Files:**
- Create: `service/src/Switchyard.Modules.Workflows/Switchyard.Modules.Workflows.csproj`
- Create: `service/src/Switchyard.Modules.Workflows/WorkflowsOptions.cs`
- Create: `service/src/Switchyard.Modules.Workflows/WorkflowsModule.cs`
- Create: `service/src/Switchyard.Modules.Workflows/WorkflowsInitializer.cs`
- Create: `service/tests/Switchyard.IntegrationTests/SkeletonAppFactory.cs`
- Modify: `service/src/Switchyard.Host/Switchyard.Host.csproj` (add ProjectReference to the module)
- Modify: `service/tests/Switchyard.IntegrationTests/Switchyard.IntegrationTests.csproj` (add the module ProjectReference line deferred from Task 1)
- Modify: `service/tests/Switchyard.IntegrationTests/BootSmokeTests.cs` (add the module-boot test)
- Modify: `Switchyard.sln` (add the module project)

**Interfaces:**
- Consumes: `IModule` (Task 1); the library's public wiring — `Switchyard.Workflows.Binding.{IBinderRegistry, BinderRegistry}`, `Switchyard.Workflows.Loading.{IStepTypeRegistry, StepTypeRegistry, SwitchyardDefinitionLoader}`, `Switchyard.Workflows.Schemas.{IStepSchemaProvider, StepSchemaProvider}`, `Switchyard.Workflows.ErrorHandling.{IStepErrorPolicyStore, StepErrorPolicyStore, StepErrorPolicyEnforcer}`, `Switchyard.Workflows.Persistence.ScopedWorkflowDataSerialization`; workflow-core's `WorkflowCore.Interface.{IWorkflowHost, IWorkflowRegistry, IPersistenceProvider}`.
- Produces: `WorkflowsOptions` bound from the `"Workflows"` config section with `ConnectionString`, `DatabaseName`, `ApiUrl`; `SkeletonAppFactory : WebApplicationFactory<Program>, IAsyncLifetime` exposing `.ConnectionString` and `.DatabaseName`.

- [ ] **Step 1: Create the module project and wire references**

`Switchyard.Modules.Workflows.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <PackageReference Include="FastEndpoints" />
    <PackageReference Include="WorkflowCore" />
    <PackageReference Include="WorkflowCore.Persistence.MongoDB" />
    <PackageReference Include="MongoDB.Driver" />
    <PackageReference Include="Newtonsoft.Json" />
    <PackageReference Include="Microsoft.Extensions.Http" />
    <ProjectReference Include="..\Switchyard.SharedKernel\Switchyard.SharedKernel.csproj" />
    <ProjectReference Include="..\Switchyard.Web\Switchyard.Web.csproj" />
    <ProjectReference Include="..\..\..\src\Switchyard.Workflows\Switchyard.Workflows.csproj" />
  </ItemGroup>
</Project>
```

Add to `Switchyard.Host.csproj`:

```xml
<ProjectReference Include="..\Switchyard.Modules.Workflows\Switchyard.Modules.Workflows.csproj" />
```

Add back to `Switchyard.IntegrationTests.csproj` the line deferred in Task 1:

```xml
<ProjectReference Include="..\..\src\Switchyard.Modules.Workflows\Switchyard.Modules.Workflows.csproj" />
```

Add the project to the solution:

```bash
dotnet sln Switchyard.sln add service/src/Switchyard.Modules.Workflows/Switchyard.Modules.Workflows.csproj
```

- [ ] **Step 2: Write WorkflowsOptions**

`WorkflowsOptions.cs`:

```csharp
namespace Switchyard.Modules.Workflows;

/// <summary>Bound from the "Workflows" configuration section.</summary>
public sealed class WorkflowsOptions
{
    public string ConnectionString { get; set; } = "";
    public string DatabaseName { get; set; } = "switchyard";
    /// <summary>The URL CallApiStep fetches. Stubbed in tests; a real endpoint in deployment.</summary>
    public string ApiUrl { get; set; } = "";
}
```

- [ ] **Step 3: Write WorkflowsModule (contract transcription)**

`WorkflowsModule.cs`. This mirrors `ParallelMongoPersistenceTests.BuildHost` / `DiConstructedStepTests.BuildHost` verbatim in wiring order, moved into a module. Steps and the toy record store are registered here but their types arrive in Task 3 — the two `AddTransient` step lines and the store registration are added in Task 3 Step 6.

```csharp
using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Switchyard.SharedKernel;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Schemas;
using WorkflowCore.Interface;   // AddWorkflow / UseMongoDB / UsePollInterval extension methods
using WorkflowCore.Models;

namespace Switchyard.Modules.Workflows;

internal sealed class WorkflowsModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration["Workflows:ConnectionString"]
            ?? throw new InvalidOperationException("Workflows:ConnectionString is not configured.");
        var databaseName = configuration["Workflows:DatabaseName"] ?? "switchyard";

        services.AddOptions<WorkflowsOptions>().BindConfiguration("Workflows");

        services.AddWorkflow(options =>
        {
            options.UseMongoDB(connectionString, databaseName);
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });

        // The library's host-integration contract (NOTES.md), transcribed into the module.
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        // IStepTypeRegistry is registered in Task 3 once the toy step types exist.
        services.AddSingleton<SwitchyardDefinitionLoader>();       // DI-resolved: writes/reads share one store instance
        services.AddSingleton<StepErrorPolicyEnforcer>();

        services.AddHostedService<WorkflowsInitializer>();
    }
}
```

> `AddWorkflow`, `UseMongoDB`, and `UsePollInterval` resolve from the workflow-core packages. The library's tests compile with `using WorkflowCore.Interface;` and `using Microsoft.Extensions.DependencyInjection;` present; if the compiler cannot find `UseMongoDB`, add `using WorkflowCore;`. Do not guess further — match whatever using-set makes `Switchyard.Workflows.Tests` compile.

- [ ] **Step 4: Write WorkflowsInitializer (host lifecycle)**

`WorkflowsInitializer.cs`. Task 2 version starts the host and attaches the enforcer but registers no definition (the toy definition and its steps arrive in Task 3, which adds the two marked lines).

```csharp
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Persistence;
using WorkflowCore.Interface;

namespace Switchyard.Modules.Workflows;

/// <summary>Owns the workflow-core host lifecycle inside the chassis. workflow-core's AddWorkflow
/// registers IWorkflowHost but starts nothing; the host must be started by hand, so this hosted
/// service does it — after registering the Bson serializer the Mongo provider needs and attaching
/// the library's maxRetries enforcer.</summary>
internal sealed class WorkflowsInitializer(
    IWorkflowHost host,
    IWorkflowRegistry registry,
    SwitchyardDefinitionLoader loader,
    StepErrorPolicyEnforcer enforcer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Must run before the first Mongo persist. Scopes a JObject Bson serializer to
        // WorkflowInstance.Data only (ADR-0006). Safe here: no instance is persisted until an
        // endpoint starts one, which is after startup completes.
        ScopedWorkflowDataSerialization.EnsureRegistered();

        // Task 3 adds, right here:
        //   var json = ReadEmbeddedDefinition();
        //   registry.RegisterWorkflow(loader.Load(json));

        host.OnStepError += enforcer.Handle;
        host.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        host.Stop();
        return Task.CompletedTask;
    }
}
```

> The unused `registry`/`loader` parameters are wired now so Task 3 only edits `StartAsync`, not the constructor. If the compiler warns on unused parameters, that is expected until Task 3; do not remove them.

- [ ] **Step 5: Write SkeletonAppFactory (Mongo-backed test host)**

`SkeletonAppFactory.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EphemeralMongo;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Switchyard.IntegrationTests;

/// <summary>Boots Switchyard.Host over an ephemeral single-node replica-set Mongo (workflow-core
/// needs transactions), injecting the connection settings the Workflows module reads at
/// registration. Task 4 subclasses/extends this to stub the toy API client.</summary>
public class SkeletonAppFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private IMongoRunner? _runner;

    public string ConnectionString { get; private set; } = "";
    public string DatabaseName => "switchyard_skeleton";

    public async Task InitializeAsync()
    {
        _runner = await MongoRunner.RunAsync(new MongoRunnerOptions { UseSingleNodeReplicaSet = true });
        ConnectionString = _runner.ConnectionString;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workflows:ConnectionString"] = ConnectionString,
                ["Workflows:DatabaseName"] = DatabaseName,
                ["Workflows:ApiUrl"] = "http://toy-api.local/echo",
            });
        });
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        _runner?.Dispose();
    }
}
```

> `InitializeAsync` runs before `ConfigureWebHost` reads `ConnectionString` because xUnit invokes `IAsyncLifetime.InitializeAsync` before the test touches the factory, and `CreateClient()` (which triggers `ConfigureWebHost`) happens inside the test body. If a race ever surfaces (empty connection string), move the `MongoRunner.RunAsync` into the constructor.

- [ ] **Step 6: Write the module-boot test**

Add to `BootSmokeTests.cs`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using WorkflowCore.Interface;
```

```csharp
    [Fact]
    public async Task Host_boots_with_workflows_module_and_starts_the_workflow_host()
    {
        await using var factory = new SkeletonAppFactory();
        await ((Xunit.IAsyncLifetime)factory).InitializeAsync();
        try
        {
            // Forces the host to build (ValidateOnBuild/ValidateScopes) and run hosted services,
            // including WorkflowsInitializer.StartAsync -> host.Start().
            var client = factory.CreateClient();
            var live = await client.GetAsync("/health/live");
            live.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

            // The library contract resolved and workflow-core registered its host.
            factory.Services.GetService<IWorkflowHost>().Should().NotBeNull();
        }
        finally
        {
            await ((Xunit.IAsyncLifetime)factory).DisposeAsync();
        }
    }
```

- [ ] **Step 7: Run the module-boot test**

Run: `dotnet test Switchyard.sln --filter "FullyQualifiedName~BootSmokeTests"`
Expected: PASS (2 tests).

> **This is the spec's §4 integration risk made concrete.** If `ValidateOnBuild` throws about a workflow-core captive/scoped-in-singleton dependency, do NOT blanket-disable validation. Use superpowers:systematic-debugging: read the exact type in the exception, and prefer the narrowest fix (the library's own tests build the same graph without validation, so the offending registration is knowable). Only if a workflow-core-internal registration genuinely cannot satisfy `ValidateOnBuild` is relaxing that one flag justified — and then say so in the commit, because it is a real deviation from the jig chassis.

- [ ] **Step 8: Commit**

```bash
git add service/ Switchyard.sln
git commit -m "feat: Workflows module boots the workflow-core host in the chassis (Task 2)"
```

---

### Task 3: Toy steps, record store, and the embedded definition

Add the two DI-constructed steps (the library's primary construction path), the durable Mongo record store, and the embedded toy workflow definition. Wire them into the module and make the initializer load the definition.

**Files:**
- Create: `service/src/Switchyard.Modules.Workflows/Domain/ToyRecord.cs`
- Create: `service/src/Switchyard.Modules.Workflows/Domain/IToyRecordStore.cs`
- Create: `service/src/Switchyard.Modules.Workflows/Infrastructure/MongoToyRecordStore.cs`
- Create: `service/src/Switchyard.Modules.Workflows/Infrastructure/CallApiStep.cs`
- Create: `service/src/Switchyard.Modules.Workflows/Infrastructure/WriteRecordStep.cs`
- Create: `service/src/Switchyard.Modules.Workflows/toy-workflow.json`
- Modify: `service/src/Switchyard.Modules.Workflows/Switchyard.Modules.Workflows.csproj` (embed the json)
- Modify: `service/src/Switchyard.Modules.Workflows/WorkflowsModule.cs` (register steps, store, step-type registry, http client)
- Modify: `service/src/Switchyard.Modules.Workflows/WorkflowsInitializer.cs` (load + register the definition)
- Create: `service/tests/Switchyard.IntegrationTests/ToyRecordStoreTests.cs`

**Interfaces:**
- Consumes: `WorkflowsOptions` (Task 2); library `Switchyard.Workflows.Steps.{SchemaStep<TIn,TOut>, Unit}`; `WorkflowCore.Interface.IStepExecutionContext`.
- Produces: `ToyRecord { string Id; string Payload; DateTime CreatedUtc }`; `IToyRecordStore { Task Save(ToyRecord, CancellationToken); Task<ToyRecord?> Get(string id, CancellationToken) }`; `MongoToyRecordStore`; `CallApiStep : SchemaStep<JObject, ApiResult>` with `ApiResult { string Payload }`; `WriteRecordStep : SchemaStep<WriteRecordIn, Unit>` with `WriteRecordIn { string Payload }`. Step-type registry keys: `"call-api"` → `CallApiStep`, `"write-record"` → `WriteRecordStep`.

- [ ] **Step 1: Write the failing store round-trip test**

`ToyRecordStoreTests.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EphemeralMongo;
using FluentAssertions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Switchyard.Modules.Workflows;
using Switchyard.Modules.Workflows.Domain;
using Switchyard.Modules.Workflows.Infrastructure;
using Xunit;

namespace Switchyard.IntegrationTests;

public class ToyRecordStoreTests : IAsyncLifetime
{
    private IMongoRunner? _runner;
    private MongoToyRecordStore _store = null!;

    public async Task InitializeAsync()
    {
        _runner = await MongoRunner.RunAsync(new MongoRunnerOptions { UseSingleNodeReplicaSet = true });
        var options = Options.Create(new WorkflowsOptions
        {
            ConnectionString = _runner.ConnectionString,
            DatabaseName = "switchyard_store_test",
        });
        _store = new MongoToyRecordStore(new MongoClient(_runner.ConnectionString), options);
    }

    public Task DisposeAsync()
    {
        _runner?.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Saved_record_is_readable_by_id()
    {
        var record = new ToyRecord { Id = Guid.NewGuid().ToString(), Payload = "hello", CreatedUtc = DateTime.UtcNow };

        await _store.Save(record, CancellationToken.None);
        var read = await _store.Get(record.Id, CancellationToken.None);

        read.Should().NotBeNull();
        read!.Payload.Should().Be("hello");
    }
}
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test Switchyard.sln --filter "FullyQualifiedName~ToyRecordStoreTests"`
Expected: FAIL to compile — `ToyRecord`, `IToyRecordStore`, `MongoToyRecordStore` do not exist yet.

- [ ] **Step 3: Write the domain types**

`Domain/ToyRecord.cs`:

```csharp
using System;

namespace Switchyard.Modules.Workflows.Domain;

/// <summary>The durable side effect the toy workflow produces — separate from workflow state,
/// which is the point: "write a record" means a real record in the outside world.</summary>
public sealed class ToyRecord
{
    public string Id { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
}
```

`Domain/IToyRecordStore.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;

namespace Switchyard.Modules.Workflows.Domain;

public interface IToyRecordStore
{
    Task Save(ToyRecord record, CancellationToken ct);
    Task<ToyRecord?> Get(string id, CancellationToken ct);
}
```

- [ ] **Step 4: Write the Mongo store**

`Infrastructure/MongoToyRecordStore.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Switchyard.Modules.Workflows.Domain;

namespace Switchyard.Modules.Workflows.Infrastructure;

/// <summary>Writes ToyRecord to a "toy_records" collection in the same Mongo database workflow-core
/// persists to. The driver maps the "Id" string property to _id by convention.</summary>
internal sealed class MongoToyRecordStore : IToyRecordStore
{
    private readonly IMongoCollection<ToyRecord> _collection;

    public MongoToyRecordStore(IMongoClient client, IOptions<WorkflowsOptions> options)
    {
        _collection = client.GetDatabase(options.Value.DatabaseName).GetCollection<ToyRecord>("toy_records");
    }

    public Task Save(ToyRecord record, CancellationToken ct) => _collection.InsertOneAsync(record, cancellationToken: ct);

    public async Task<ToyRecord?> Get(string id, CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(r => r.Id == id, cancellationToken: ct);
        return await cursor.FirstOrDefaultAsync(ct);
    }
}
```

- [ ] **Step 5: Run the store test to verify it passes**

Run: `dotnet test Switchyard.sln --filter "FullyQualifiedName~ToyRecordStoreTests"`
Expected: PASS (1 test).

- [ ] **Step 6: Write the two steps**

`Infrastructure/CallApiStep.cs`:

```csharp
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;

namespace Switchyard.Modules.Workflows.Infrastructure;

/// <summary>The output DTO CallApiStep writes to the workflow document at its outputPath.</summary>
public sealed class ApiResult
{
    public string Payload { get; set; } = "";
}

/// <summary>DI-constructed (the library's primary path): injects a named HttpClient and the
/// configured URL, fetches it, and returns the body as ApiResult. Bound to Data via outputPath.</summary>
public sealed class CallApiStep : SchemaStep<JObject, ApiResult>
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly WorkflowsOptions _options;

    public CallApiStep(IHttpClientFactory httpClientFactory, IOptions<WorkflowsOptions> options)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
    }

    protected override async Task<ApiResult> Execute(JObject input, IStepExecutionContext ctx)
    {
        var client = _httpClientFactory.CreateClient("toy-api");
        var body = await client.GetStringAsync(_options.ApiUrl);
        return new ApiResult { Payload = body };
    }
}
```

`Infrastructure/WriteRecordStep.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Switchyard.Modules.Workflows.Domain;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;

namespace Switchyard.Modules.Workflows.Infrastructure;

/// <summary>The input DTO WriteRecordStep binds from the workflow document at its inputPath.</summary>
public sealed class WriteRecordIn
{
    public string Payload { get; set; } = "";
}

/// <summary>DI-constructed: injects the durable store and writes a ToyRecord. Output is Unit — a
/// side-effect-only leaf, no write-back to Data.</summary>
public sealed class WriteRecordStep : SchemaStep<WriteRecordIn, Unit>
{
    private readonly IToyRecordStore _store;

    public WriteRecordStep(IToyRecordStore store)
    {
        _store = store;
    }

    protected override async Task<Unit> Execute(WriteRecordIn input, IStepExecutionContext ctx)
    {
        await _store.Save(
            new ToyRecord { Id = Guid.NewGuid().ToString(), Payload = input.Payload, CreatedUtc = DateTime.UtcNow },
            CancellationToken.None);
        return Unit.Value;
    }
}
```

> `Unit` and `SchemaStep<TIn,TOut>` live in `Switchyard.Workflows.Steps` (confirmed in `ParallelMongoPersistenceTests`, which uses `SchemaStep<JObject, Unit>` and `Unit.Value`). `Execute` is `protected override`, mirroring every step in the library's tests. These steps are verified through the Task 4 end-to-end test, not a direct unit test, because `Execute` is protected and only meaningful once bound and run by the host.

- [ ] **Step 7: Embed the toy definition**

`toy-workflow.json`:

```json
{
  "id": "toy",
  "version": 1,
  "steps": [
    { "id": "call", "stepType": "call-api", "outputPath": "$.api", "next": "write" },
    { "id": "write", "stepType": "write-record", "inputPath": "$.api" }
  ]
}
```

Add to `Switchyard.Modules.Workflows.csproj`:

```xml
  <ItemGroup>
    <EmbeddedResource Include="toy-workflow.json" />
  </ItemGroup>
```

> The embedded resource's manifest name is `Switchyard.Modules.Workflows.toy-workflow.json` (default: assembly name + `.` + file path with `/`→`.`). The initializer reads it by that exact name in the next step.

- [ ] **Step 8: Register steps, store, http client, and step-type registry in the module**

In `WorkflowsModule.cs`, add these usings:

```csharp
using System;
using System.Collections.Generic;
using MongoDB.Driver;
using Switchyard.Modules.Workflows.Domain;
using Switchyard.Modules.Workflows.Infrastructure;
```

Replace the `// IStepTypeRegistry is registered in Task 3...` comment with the registry, and add the store, http client, and step registrations (place after the existing contract registrations, before `AddHostedService`):

```csharp
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["call-api"] = typeof(CallApiStep),
            ["write-record"] = typeof(WriteRecordStep),
        }));

        // The toy record store shares the same Mongo instance workflow-core persists to. The client
        // is a thread-safe, long-lived handle (the driver's guidance), so it is a singleton.
        services.AddSingleton<IMongoClient>(new MongoClient(connectionString));
        services.AddSingleton<IToyRecordStore, MongoToyRecordStore>();

        services.AddHttpClient("toy-api");

        // Steps are DI-constructed transients — the library's primary construction path.
        services.AddTransient<CallApiStep>();
        services.AddTransient<WriteRecordStep>();
```

Add `using Switchyard.Workflows.Loading;` is already present (for `SwitchyardDefinitionLoader`); `StepTypeRegistry` lives in the same namespace.

- [ ] **Step 9: Make the initializer load the definition**

In `WorkflowsInitializer.cs`, add usings:

```csharp
using System;
using System.IO;
```

Replace the `// Task 3 adds, right here:` comment block in `StartAsync` with:

```csharp
        registry.RegisterWorkflow(loader.Load(ReadEmbeddedDefinition()));
```

Add this method to the class:

```csharp
    private static string ReadEmbeddedDefinition()
    {
        var assembly = typeof(WorkflowsInitializer).Assembly;
        const string resourceName = "Switchyard.Modules.Workflows.toy-workflow.json";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
```

- [ ] **Step 10: Build to verify the module compiles and the definition loads at boot**

Run: `dotnet test Switchyard.sln --filter "FullyQualifiedName~Host_boots_with_workflows_module"`
Expected: PASS. The initializer now calls `loader.Load(...)` at startup; if the definition is malformed or a step type is unregistered, `Load()` throws at boot and this test fails loud — which is the loader's fail-fast doing its job.

- [ ] **Step 11: Commit**

```bash
git add service/
git commit -m "feat: toy steps, Mongo record store, and embedded definition (Task 3)"
```

---

### Task 4: Endpoints and the end-to-end walking-skeleton proof

Add the two endpoints and the test that proves the skeleton walks: start the toy workflow over HTTP, poll until complete, and assert the durable record landed in Mongo.

**Files:**
- Create: `service/src/Switchyard.Modules.Workflows/Transport/StartInstanceEndpoint.cs`
- Create: `service/src/Switchyard.Modules.Workflows/Transport/GetInstanceStatusEndpoint.cs`
- Modify: `service/tests/Switchyard.IntegrationTests/SkeletonAppFactory.cs` (stub the toy API client)
- Create: `service/tests/Switchyard.IntegrationTests/WalkingSkeletonTests.cs`

**Interfaces:**
- Consumes: `ResultEndpoint<TRequest,TResponse>` (Task 1); `WorkflowCore.Interface.{IWorkflowHost, IPersistenceProvider}`; `WorkflowCore.Models.{WorkflowInstance, WorkflowStatus}`; `IToyRecordStore` and `ToyRecord` (Task 3).
- Produces: `POST /instances` → `{ instanceId }`; `GET /instances/{id}` → `{ instanceId, status, data }` or 404.

- [ ] **Step 1: Write the failing end-to-end test**

First extend `SkeletonAppFactory` to stub the `"toy-api"` client so no external call happens. Add to `SkeletonAppFactory.cs`:

```csharp
using System.Net;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
```

Add a nested stub handler and override `ConfigureWebHost` to reconfigure the named client. Change the class so `ConfigureWebHost` also calls `ConfigureTestServices`:

```csharp
    /// <summary>The canned body the stubbed toy API returns; the record's Payload ends up equal to it.</summary>
    public const string StubApiBody = "hello-from-stub";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workflows:ConnectionString"] = ConnectionString,
                ["Workflows:DatabaseName"] = DatabaseName,
                ["Workflows:ApiUrl"] = "http://toy-api.local/echo",
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient("toy-api")
                .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(StubApiBody));
        });
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
```

Now `WalkingSkeletonTests.cs`:

```csharp
using System;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MongoDB.Driver;
using Switchyard.Modules.Workflows.Domain;
using Xunit;

namespace Switchyard.IntegrationTests;

public class WalkingSkeletonTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();
    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private sealed record StartResponse(string InstanceId);
    private sealed record StatusResponse(string InstanceId, string Status, string Data);

    [Fact]
    public async Task Toy_workflow_runs_end_to_end_and_writes_a_durable_record()
    {
        var client = _factory.CreateClient();

        // Start the toy workflow.
        var start = await client.PostAsync("/instances", content: null);
        start.EnsureSuccessStatusCode();
        var started = await start.Content.ReadFromJsonAsync<StartResponse>();
        started!.InstanceId.Should().NotBeNullOrEmpty();

        // Poll status until Complete (bounded, so a stall fails loud).
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        StatusResponse? status = null;
        while (DateTime.UtcNow < deadline)
        {
            var resp = await client.GetAsync($"/instances/{started.InstanceId}");
            if (resp.IsSuccessStatusCode)
            {
                status = await resp.Content.ReadFromJsonAsync<StatusResponse>();
                if (status!.Status == "Complete") break;
            }
            await Task.Delay(200);
        }

        status.Should().NotBeNull();
        status!.Status.Should().Be("Complete");

        // The proof: the durable side effect landed in Mongo, read straight from the store.
        var collection = new MongoClient(_factory.ConnectionString)
            .GetDatabase(_factory.DatabaseName)
            .GetCollection<ToyRecord>("toy_records");
        var records = await (await collection.FindAsync(FilterDefinition<ToyRecord>.Empty)).ToListAsync();

        records.Should().ContainSingle();
        records[0].Payload.Should().Be(SkeletonAppFactory.StubApiBody);
    }
}
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test Switchyard.sln --filter "FullyQualifiedName~WalkingSkeletonTests"`
Expected: FAIL — `POST /instances` returns 404 (the endpoints do not exist yet).

- [ ] **Step 3: Write the start endpoint**

`Transport/StartInstanceEndpoint.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Switchyard.SharedKernel;
using Switchyard.Web;
using WorkflowCore.Interface;

namespace Switchyard.Modules.Workflows.Transport;

public sealed class StartInstanceRequest { }

public sealed class StartInstanceResponse
{
    public string InstanceId { get; set; } = "";
}

internal sealed class StartInstanceEndpoint(IWorkflowHost host)
    : ResultEndpoint<StartInstanceRequest, StartInstanceResponse>
{
    public override void Configure()
    {
        Post("/instances");
        AllowAnonymous();
    }

    public override async Task HandleAsync(StartInstanceRequest req, CancellationToken ct)
    {
        var instanceId = await host.StartWorkflow("toy", new JObject());
        Result<StartInstanceResponse> result = new StartInstanceResponse { InstanceId = instanceId };
        await SendResultAsync(result, r => r, ct);
    }
}
```

- [ ] **Step 4: Write the status endpoint**

`Transport/GetInstanceStatusEndpoint.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Switchyard.SharedKernel;
using Switchyard.Web;
using WorkflowCore.Interface;

namespace Switchyard.Modules.Workflows.Transport;

public sealed class GetInstanceRequest
{
    public string Id { get; set; } = "";
}

public sealed class InstanceStatusResponse
{
    public string InstanceId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Data { get; set; } = "";
}

internal sealed class GetInstanceStatusEndpoint(IPersistenceProvider persistence)
    : ResultEndpoint<GetInstanceRequest, InstanceStatusResponse>
{
    public override void Configure()
    {
        Get("/instances/{id}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(GetInstanceRequest req, CancellationToken ct)
    {
        var instance = await persistence.GetWorkflowInstance(req.Id);
        Result<InstanceStatusResponse> result = instance is null
            ? Error.NotFound($"instance {req.Id} not found")
            : new InstanceStatusResponse
            {
                InstanceId = instance.Id,
                Status = instance.Status.ToString(),
                Data = ((JObject)instance.Data).ToString(Newtonsoft.Json.Formatting.None),
            };
        await SendResultAsync(result, r => r, ct);
    }
}
```

> `Data` is serialized to a JSON string with Newtonsoft rather than returned as a raw `JObject`, because FastEndpoints serializes responses with System.Text.Json, which does not round-trip a Newtonsoft `JObject` correctly. The test asserts on `Status` and on the Mongo record, not on `Data`, but returning it as a string keeps the endpoint honest and STJ-safe. If `GetWorkflowInstance` throws instead of returning null for an unknown id, wrap the read in a try/catch and map to `Error.NotFound` — decide by observing the first run.

- [ ] **Step 5: Run the end-to-end test to verify it passes**

Run: `dotnet test Switchyard.sln --filter "FullyQualifiedName~WalkingSkeletonTests"`
Expected: PASS (1 test). If it times out at 20s, the workflow stalled — check the initializer registered the definition, both steps are DI-registered, and `EnsureRegistered()` ran (a persist failure from a missing serializer manifests exactly as a stall, per `ParallelMongoPersistenceTests`' remarks).

- [ ] **Step 6: Run the full solution suite to confirm no cross-project Mongo flake**

Run: `dotnet test Switchyard.sln`
Expected: PASS — the library's suite plus the four new service tests, with the service `xunit.runner.json` serializing its Mongo tests. Run it twice to confirm determinism (the library's own history of a Mongo parallelism flake is why).

- [ ] **Step 7: Commit**

```bash
git add service/
git commit -m "feat: start/status endpoints and end-to-end walking-skeleton proof (Task 4)"
```

---

## Self-Review

**Spec coverage:**
- "Prove the host-integration contract inside a jig module" → Task 2 (wiring boots) + Task 4 (runs end to end). Covered.
- DI-constructed steps as the primary path → Task 3 steps + registrations; proven by Task 4. Covered.
- `EnsureRegistered()` before first persist → Task 2/3 initializer `StartAsync`. Covered.
- Enforcer attached to `host.OnStepError` → Task 2 initializer. Covered.
- Two endpoints (start, status) → Task 4. Covered.
- Real Mongo, single-node replica set → `SkeletonAppFactory` and `ToyRecordStoreTests`. Covered.
- Durable record as a real side effect, asserted observably → Task 4 reads Mongo directly. Covered.
- Single solution; service→library reference only → Global Constraints + Task 1/2 csprojs. Covered.
- Test-parallelism constraint (service `xunit.runner.json`) → Task 1 Step 1 + Task 4 Step 6. Covered.
- Host-lifecycle ordering risk (spec §4) → Task 2 Step 7 watch note. Covered.
- Out-of-scope items (UI, lock, harness, definition API, template) → none appear as tasks. Correctly absent.

**Placeholder scan:** No TBD/TODO. The two "decide by observing the first run" notes (`ValidateOnBuild` fix, `GetWorkflowInstance` null-vs-throw) are genuine runtime-observable branches with a stated default and a debugging skill to apply, not vague hand-waves. The deferred-line markers (IStepTypeRegistry in Task 2, definition load in Task 3) are explicit cross-task edits with exact code given where they land.

**Type consistency:** `IModule.Register(IServiceCollection, IConfiguration)` is used consistently in `ModuleDiscovery`, `WorkflowsModule`, and the design note. `WorkflowsOptions.{ConnectionString, DatabaseName, ApiUrl}` match across module, options, factory, and store. `ToyRecord.{Id, Payload, CreatedUtc}` and `IToyRecordStore.{Save, Get}` match between Task 3 definitions and Task 4 assertions. Step-type keys `"call-api"`/`"write-record"` match the registry and `toy-workflow.json`. `ApiResult.Payload` (outputPath `$.api`) binds to `WriteRecordIn.Payload` (inputPath `$.api`) — consistent. `SendResultAsync(result, r => r, ct)` uses the Task 1 signature `SendResultAsync<T>(Result<T>, Func<T,TResponse>, CancellationToken)` with `T == TResponse`.

---

## Corrections applied during execution

The plan's code snippets carried defects that only surfaced against the real toolchain. Each was resolved by a recorded ruling during execution; the merged code differs from the snippets above on exactly these points. Listed so a future reader trusts the merged code over the snippet, not the reverse.

1. **`Microsoft.Extensions.DependencyModel` is a required dependency (Tasks 0/1).** `ModuleDiscovery` uses `DependencyContext.Default`, so `Directory.Packages.props` carries `<PackageVersion Include="Microsoft.Extensions.DependencyModel" Version="10.0.10" />` and `Switchyard.Host.csproj` a versionless `<PackageReference>` to it. The Task 0 package list and Task 1 Host.csproj snippet above omit it.
2. **FastEndpoints is gated on endpoint presence, not wired unconditionally (Task 1).** FastEndpoints 8.2.0 throws if it initializes and finds zero endpoint declarations, and the chassis has none until Task 4. `Program.cs` computes `endpointAssemblies = moduleAssemblies.Where(a => a.GetTypes().Any(t => typeof(IEndpoint).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false }))` and wires both `AddFastEndpoints` and `UseFastEndpoints` only when that set is non-empty. The health check stays outside the gate. FastEndpoints is therefore dark through Tasks 1-3 and activates in Task 4. The Task 1 `Program.cs` snippet's unconditional `AddFastEndpoints`/`UseFastEndpoints` is wrong.
3. **The module does not reference `Microsoft.Extensions.Http` (Task 2).** `<FrameworkReference Include="Microsoft.AspNetCore.App" />` already supplies `IHttpClientFactory`/`AddHttpClient`; an explicit package reference is redundant (NU1510) and was removed. The Task 2 module csproj snippet lists it — omit it.
4. **`Unit` is a module-local type (Task 3).** The library's `Unit` is a private test-only record, not a public type in `Switchyard.Workflows.Steps`. `WriteRecordStep`'s `SchemaStep<WriteRecordIn, Unit>` binds a local `public sealed record Unit { public static readonly Unit Value = new(); }` defined in the module. The `write` step has no `outputPath`, so the discarded output never reaches `Data`.
5. **`MongoToyRecordStore` is `public`, not `internal` (Task 3).** `ToyRecordStoreTests` constructs it across the assembly boundary and there is no `InternalsVisibleTo`.
6. **`StartInstanceEndpoint` uses FastEndpoints' `EmptyRequest` (Task 4).** A zero-property custom request DTO throws `NotSupportedException` in FastEndpoints' `RequestBinder<T>` static constructor. `StartInstanceRequest` was removed.
7. **`GetInstanceStatusEndpoint` catches the unknown-id throw and hardens the `Data` cast (Task 4).** `IPersistenceProvider.GetWorkflowInstance` throws `InvalidOperationException` for an unknown id rather than returning null; the endpoint narrowly catches that and maps to `Error.NotFound` (→ 404), without swallowing other exception types. `Data` is rendered with a safe cast: `(instance.Data as JObject)?.ToString(Newtonsoft.Json.Formatting.None) ?? ""`.

**Layout note (post-execution restructure).** After the skeleton merged green, the repository was restructured into two peer subtrees: the engine library moved from the repo-root `src/` into `engine/src/` (its tests into `engine/tests/`), mirroring the service's `service/src` + `service/tests`. The `src/Switchyard.Workflows...` paths in the task steps above are the paths as they stood during execution; the current tree roots the library under `engine/`. `LoaderLeafTests.ReadLoaderSource` (which reads the loader source off disk via `[CallerFilePath]`) was updated to walk the new `engine/tests → engine → engine/src` topology. See the spec's "Architecture and layout" for the final layout.
