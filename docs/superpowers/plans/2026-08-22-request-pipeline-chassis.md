# Request Pipeline Chassis and Meta Layer Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Bring the Shokunin service's HTTP request pipeline and meta layer up to the webapi blueprint's Part 3 and Part 8, so the four feature slices that follow produce blueprint-correct endpoints by construction rather than by review.

**Architecture:** A Roslyn analyzer turns the endpoint contract into compiler errors; every route carries its own `/v{n}/` segment so one endpoint can move to v2 alone; one ProblemDetails shape covers validation failures, modeled `Result` failures, and unexpected faults; identity reaches modules through an `ICurrentUser` abstraction rather than `HttpContext`; and a generated TypeScript client plus a CI drift gate stop the wire contract from drifting from the API.

**Tech Stack:** .NET 10 (SDK 10.0.102 pinned in `global.json`), FastEndpoints 8.2.0, FastEndpoints.Swagger 8.2.0, Scalar.AspNetCore 2.17.1, Roslyn (Microsoft.CodeAnalysis.CSharp 4.14.0) targeting netstandard2.0, Microsoft.CodeAnalysis.CSharp.Analyzer.Testing.XUnit 1.1.2, xUnit + FluentAssertions, Bun with @openapi-codegen/cli 3.1.0 and @openapi-codegen/typescript 11.1.0, GitHub Actions.

**Spec:** `docs/superpowers/specs/2026-08-22-request-pipeline-chassis-design.md`

## Global Constraints

- Build and test with `dotnet test Shokunin.sln -maxcpucount:1`. The `-maxcpucount:1` is required, not optional — without it the solution's three test projects contend over ephemeral Mongo and Postgres instances and flake. This applies to every test run in this plan and to the CI workflow.
- Never fork workflow-core. Nothing in this plan touches workflow-core; if a task appears to need a change there, stop and report.
- US English throughout: docs, commits, comments, identifiers, user-facing strings.
- Conventional Commits: `type(scope): subject`.
- Markdown is one line per paragraph, never hard-wrapped to a column width. A PostToolUse hook (`.claude/hooks/check-hard-wraps.ts`) fails the edit otherwise.
- `main` is protection-locked. All work lands on the existing branch `feat/request-pipeline-chassis` and merges by PR.
- Commit messages, code comments, identifiers, and docs stay sober — no character voice, no jokes.
- The repository sets `UseArtifactsOutput=true` in the root `Directory.Build.props`, so build output goes to `artifacts/bin/<ProjectName>/<configuration>/`, **not** `bin/<Configuration>/<tfm>/`. Any script or workflow that references a built DLL by path must use the artifacts layout.
- Package versions are centrally managed in `Directory.Packages.props` (`ManagePackageVersionsCentrally=true`). A `.csproj` references a package by name only, without a `Version` attribute.

---

## Resolved before planning

Two questions the spec left open are now closed; do not reopen them during implementation.

**FastEndpoints native versioning is rejected; use literal routes.** The spec made reading the FastEndpoints versioning documentation the first implementation task. That has been done. FastEndpoints shapes versioned routes as a **suffix** — `Version(1)` with `c.Versioning.Prefix = "v"` produces `/admin/login/v1`, not `/v1/admin/login` — which for a parameterized route would read `/instances/{id}/v1`. Worse, the default is `Version(0)`, which emits a **bare, unversioned route**, so an endpoint that simply forgets to call `Version(n)` silently publishes an unversioned path. That is precisely the failure mode `SK0003` exists to prevent, and a default that fails open is a poor foundation for a gate. Hand-written literal routes give the conventional `/v1/...` prefix shape, are greppable, and are checkable by a string analyzer.

**The codegen spec dump gets a real Postgres.** Locally `docker compose up` before `bun run codegen`; in CI a `postgres:16-alpine` service container on the `codegen-drift` job. No `--export-openapi` branch is added to `Program.cs`.

## Deviation from the spec, recorded

The spec said test-only endpoints would live in the integration test assembly and therefore fall outside the `Shokunin.Modules.*` prefix that `SK0001` keys on. That does not work: `ModuleDiscovery` (`service/src/Shokunin.Host/ModuleDiscovery.cs`) finds module assemblies by scanning `DependencyContext.Default` for names starting with `Shokunin.Modules.`, so an endpoint in `Shokunin.IntegrationTests` would never be registered with FastEndpoints at all, and forcing it in would require a production hook in `Program.cs` purely to serve tests.

Instead, Task 5 creates a small project named `Shokunin.Modules.TestSupport` under `service/tests/`. Because it follows the module naming convention it is discovered automatically in the test host, and because only `Shokunin.IntegrationTests` references it, it is absent from the deployed host's dependency graph entirely — no production code changes. The consequence is that its endpoints **are** subject to `SK0001` and `SK0003`, which is better than the spec's exemption: the test-support endpoints demonstrate the contract rather than dodging it.

## File Structure

**`tools/analyzers/Shokunin.Analyzers/`** — the analyzer assembly, netstandard2.0, no dependency on anything else in the repository. `EndpointContractAnalyzer.cs` holds all three rules because they share one symbol walk over endpoint types; splitting them across files would mean three walks or a shared helper with no other caller.

**`tools/analyzers/Shokunin.Analyzers.Tests/`** — xUnit tests for the analyzer, one file per rule, using source-declared stub types rather than real assembly references.

**`service/src/Directory.Build.props`** — attaches the analyzer to service projects only. The root `Directory.Build.props` covers `engine/` too, and endpoint rules have nothing to say about the statechart engine.

**`service/src/Shokunin.Web/`** — shared transport concerns. Gains `FallbackExceptionHandler.cs`. Nothing module-specific ever goes here.

**`service/src/Shokunin.SharedKernel/`** — gains `ICurrentUser.cs`, the abstraction modules consume.

**`service/src/Shokunin.Host/Security/`** — the only place that knows identity comes from HTTP. Three small files: `SecurityOptions.cs`, `AnonymousCurrentUser.cs`, `HeaderCurrentUser.cs`.

**`service/tests/Shokunin.Modules.TestSupport/`** — endpoints that exist to prove pipeline behavior, discovered only in the test host.

**`tools/codegen/`** — `dump-spec.ts` (ours, ~40 lines) and `openapi.json` (generated, committed).

**`clients/typescript/`** — the generated client, committed, never hand-edited.

---

### Task 1: Analyzer project and SK0001

**Files:**
- Create: `tools/analyzers/Shokunin.Analyzers/Shokunin.Analyzers.csproj`
- Create: `tools/analyzers/Shokunin.Analyzers/EndpointContractAnalyzer.cs`
- Create: `tools/analyzers/Shokunin.Analyzers/AnalyzerReleases.Shipped.md`
- Create: `tools/analyzers/Shokunin.Analyzers/AnalyzerReleases.Unshipped.md`
- Create: `tools/analyzers/Shokunin.Analyzers.Tests/Shokunin.Analyzers.Tests.csproj`
- Create: `tools/analyzers/Shokunin.Analyzers.Tests/AnalyzerTestHarness.cs`
- Test: `tools/analyzers/Shokunin.Analyzers.Tests/Sk0001Tests.cs`
- Modify: `Directory.Packages.props`
- Modify: `Shokunin.sln`

**Interfaces:**
- Consumes: nothing.
- Produces: `Shokunin.Analyzers.EndpointContractAnalyzer`, a `DiagnosticAnalyzer` for C#. Public constants `EndpointContractAnalyzer.ModuleAssemblyPrefix` (`"Shokunin.Modules."`). Internal descriptors `MustDeriveFromResultEndpoint` (SK0001), `AnalyzerNotWired` (SK0002, Task 2), `RouteMissingVersion` (SK0003, Task 3). Test helper `AnalyzerTestHarness.Verify(string source, params DiagnosticResult[] expected)` and `AnalyzerTestHarness.Stubs`, a string of stub type declarations every analyzer test prepends to its source.

- [ ] **Step 1: Add the package versions**

In `Directory.Packages.props`, inside the existing `<ItemGroup>`, after the `<!-- Tests -->` block, add:

```xml
    <!-- Analyzers. Microsoft.CodeAnalysis.CSharp is referenced by the netstandard2.0 analyzer
         project with PrivateAssets="all" so it never flows to consumers; 4.14.0 verified as the
         current stable on nuget.org at implementation time. The Testing.XUnit harness (1.1.2)
         drives the analyzer over in-memory source in the analyzer test project. -->
    <PackageVersion Include="Microsoft.CodeAnalysis.CSharp" Version="4.14.0" />
    <PackageVersion Include="Microsoft.CodeAnalysis.CSharp.Analyzer.Testing.XUnit" Version="1.1.2" />
```

- [ ] **Step 2: Create the analyzer project file**

Create `tools/analyzers/Shokunin.Analyzers/Shokunin.Analyzers.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <!-- netstandard2.0 is mandatory for a Roslyn analyzer: the compiler loads it into its own
         process, which is not the target framework of the projects being analyzed. Overrides the
         root Directory.Build.props net10.0. -->
    <TargetFramework>netstandard2.0</TargetFramework>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <IsPackable>false</IsPackable>
    <EnforceExtendedAnalyzerRules>true</EnforceExtendedAnalyzerRules>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.CodeAnalysis.CSharp" PrivateAssets="all" />
  </ItemGroup>

  <ItemGroup>
    <AdditionalFiles Include="AnalyzerReleases.Shipped.md" />
    <AdditionalFiles Include="AnalyzerReleases.Unshipped.md" />
  </ItemGroup>

</Project>
```

- [ ] **Step 3: Create the release-tracking files**

`EnforceExtendedAnalyzerRules` requires both files to exist or the analyzer project will not build.

Create `tools/analyzers/Shokunin.Analyzers/AnalyzerReleases.Shipped.md`:

```markdown
; Shipped analyzer releases
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md
```

Create `tools/analyzers/Shokunin.Analyzers/AnalyzerReleases.Unshipped.md`:

```markdown
; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SK0001 | Transport | Error | Module endpoint must derive from ResultEndpoint, see EndpointContractAnalyzer
SK0002 | Transport | Error | ResultEndpoint could not be resolved; SK0001 enforced nothing, see EndpointContractAnalyzer
SK0003 | Transport | Error | Endpoint route is not a versioned literal, see EndpointContractAnalyzer
```

- [ ] **Step 4: Create the analyzer test project**

Create `tools/analyzers/Shokunin.Analyzers.Tests/Shokunin.Analyzers.Tests.csproj`:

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
    <PackageReference Include="Microsoft.CodeAnalysis.CSharp.Analyzer.Testing.XUnit" />
  </ItemGroup>
  <ItemGroup>
    <!-- A plain reference, not OutputItemType="Analyzer": these tests instantiate the analyzer
         type directly and drive it over in-memory source, rather than having it run against
         this project's own compilation. -->
    <ProjectReference Include="..\Shokunin.Analyzers\Shokunin.Analyzers.csproj" />
  </ItemGroup>
</Project>
```

- [ ] **Step 5: Write the test harness**

The harness solves two problems. First, the analyzer only runs in assemblies named `Shokunin.Modules.*`, and the testing framework's default project name is not that, so a solution transform renames it. Second, the analyzer resolves `FastEndpoints.IEndpoint` and `Shokunin.Web.ResultEndpoint<,>` by metadata name; declaring stubs in the test source is enough for `GetTypeByMetadataName` to find them, which avoids wiring real reference assemblies into the harness.

Create `tools/analyzers/Shokunin.Analyzers.Tests/AnalyzerTestHarness.cs`:

```csharp
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Shokunin.Analyzers;

namespace Shokunin.Analyzers.Tests;

internal static class AnalyzerTestHarness
{
    /// <summary>Stub declarations every test source prepends. The analyzer resolves both types by
    /// metadata name, and a source-declared type resolves exactly as a referenced one does, so the
    /// tests need no real FastEndpoints or Shokunin.Web reference.</summary>
    public const string Stubs = """
        namespace FastEndpoints
        {
            public interface IEndpoint { }
            public abstract class BaseEndpoint : IEndpoint
            {
                public void Get(string route) { }
                public void Post(string route) { }
                public void Put(string route) { }
                public void Patch(string route) { }
                public void Delete(string route) { }
                public void Routes(params string[] routes) { }
                public void AllowAnonymous() { }
                public abstract void Configure();
            }
            public abstract class Endpoint<TRequest, TResponse> : BaseEndpoint { }
        }

        namespace Shokunin.Web
        {
            public abstract class ResultEndpoint<TRequest, TResponse>
                : FastEndpoints.Endpoint<TRequest, TResponse> { }
        }
        """;

    /// <summary>Runs the analyzer over Stubs + source in an assembly named like a real module, and
    /// asserts the reported diagnostics match exactly.</summary>
    public static async Task Verify(string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<EndpointContractAnalyzer, DefaultVerifier>
        {
            TestCode = Stubs + "\n" + source,
        };
        test.ExpectedDiagnostics.AddRange(expected);
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName("Shokunin.Modules.Sample").Solution);
        await test.RunAsync();
    }

    /// <summary>Same as Verify, but in an assembly outside the module naming convention, to prove
    /// the analyzer stays silent where it has no jurisdiction.</summary>
    public static async Task VerifyOutsideModules(string source)
    {
        var test = new CSharpAnalyzerTest<EndpointContractAnalyzer, DefaultVerifier>
        {
            TestCode = Stubs + "\n" + source,
        };
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName("Shokunin.Host").Solution);
        await test.RunAsync();
    }
}
```

- [ ] **Step 6: Write the failing SK0001 tests**

Create `tools/analyzers/Shokunin.Analyzers.Tests/Sk0001Tests.cs`:

```csharp
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0001Tests
{
    [Fact]
    public async Task Endpoint_deriving_from_ResultEndpoint_is_accepted()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() { Get("/v1/things"); }
            }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task Endpoint_deriving_straight_from_FastEndpoints_is_reported()
    {
        const string source = """
            using FastEndpoints;

            internal sealed class {|#0:BadEndpoint|} : Endpoint<object, object>
            {
                public override void Configure() { Get("/v1/things"); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            new DiagnosticResult("SK0001", Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("BadEndpoint"));
    }

    [Fact]
    public async Task Abstract_endpoint_base_class_is_not_reported()
    {
        const string source = """
            using FastEndpoints;

            internal abstract class SharedBase<TRequest, TResponse> : Endpoint<TRequest, TResponse> { }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task Endpoint_outside_a_module_assembly_is_not_reported()
    {
        const string source = """
            using FastEndpoints;

            internal sealed class HostEndpoint : Endpoint<object, object>
            {
                public override void Configure() { Get("/v1/things"); }
            }
            """;

        await AnalyzerTestHarness.VerifyOutsideModules(source);
    }
}
```

- [ ] **Step 7: Run the tests to verify they fail**

Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1`

Expected: compilation failure — `EndpointContractAnalyzer` does not exist yet.

- [ ] **Step 8: Write the analyzer with SK0001 only**

Create `tools/analyzers/Shokunin.Analyzers/EndpointContractAnalyzer.cs`. SK0002 and SK0003 are added in Tasks 2 and 3; the descriptors for them are declared now so `SupportedDiagnostics` matches the release-tracking file and the build does not fail on RS2000.

```csharp
using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Shokunin.Analyzers;

/// <summary>
/// Enforces the endpoint contract recorded in docs/adr/0027-request-pipeline.md.
///
/// All diagnostics are NotConfigurable: the severity lives in compiled code, so .editorconfig,
/// NoWarn, and #pragma cannot switch them off. A rule a team can quietly disable is a convention,
/// not a gate, and the whole point of moving these off review is that review forgets.
///
/// Jurisdiction is the module assemblies only (Shokunin.Modules.*). The host composes; the engine
/// has no endpoints; neither is subject to a transport rule.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EndpointContractAnalyzer : DiagnosticAnalyzer
{
    public const string ModuleAssemblyPrefix = "Shokunin.Modules.";

    private const string EndpointInterfaceMetadataName = "FastEndpoints.IEndpoint";
    private const string ResultEndpointMetadataName = "Shokunin.Web.ResultEndpoint`2";

    internal static readonly DiagnosticDescriptor MustDeriveFromResultEndpoint = new(
        id: "SK0001",
        title: "Module endpoint must derive from ResultEndpoint",
        messageFormat: "'{0}' is an endpoint in a module assembly and must derive from ResultEndpoint<TRequest, TResponse>",
        category: "Transport",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "ResultEndpoint is the single place an ErrorKind becomes an HTTP status. An endpoint deriving straight from FastEndpoints' Endpoint<,> opts out of that mapping and can invent its own status codes, which is how two endpoints come to disagree about what a conflict looks like.",
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    internal static readonly DiagnosticDescriptor AnalyzerNotWired = new(
        id: "SK0002",
        title: "ResultEndpoint could not be resolved",
        messageFormat: "This assembly declares endpoints but '{0}' could not be resolved, so SK0001 enforced nothing",
        category: "Transport",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A check that reports success because it could not find what it was checking is paperwork. Restore the reference to Shokunin.Web, or fix the ResultEndpoint type name.",
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable, WellKnownDiagnosticTags.CompilationEnd });

    internal static readonly DiagnosticDescriptor RouteMissingVersion = new(
        id: "SK0003",
        title: "Endpoint route is not a versioned literal",
        messageFormat: "The route argument on '{0}' must be a string literal beginning with a version segment such as \"/v1/\"",
        category: "Transport",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "There is no global route prefix, deliberately, so that one endpoint can move to v2 alone. That makes each route literal load-bearing: a missing version segment publishes an unversioned path into the contract. A non-literal route cannot be checked, and unverifiable is treated as failed rather than passed.",
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(MustDeriveFromResultEndpoint, AnalyzerNotWired, RouteMissingVersion);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var assemblyName = context.Compilation.AssemblyName ?? string.Empty;
        if (!assemblyName.StartsWith(ModuleAssemblyPrefix, StringComparison.Ordinal))
        {
            return;
        }

        var endpointInterface = context.Compilation.GetTypeByMetadataName(EndpointInterfaceMetadataName);
        if (endpointInterface is null)
        {
            // The assembly does not reference FastEndpoints at all, so it declares no endpoints and
            // there is nothing for any of these rules to say. This is not the SK0002 case: SK0002 is
            // about endpoints existing while ResultEndpoint cannot be found.
            return;
        }

        var resultEndpoint = context.Compilation.GetTypeByMetadataName(ResultEndpointMetadataName);

        context.RegisterSymbolAction(
            symbolContext => InspectType(symbolContext, endpointInterface, resultEndpoint),
            SymbolKind.NamedType);
    }

    private static void InspectType(
        SymbolAnalysisContext context,
        INamedTypeSymbol endpointInterface,
        INamedTypeSymbol? resultEndpoint)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || type.IsAbstract)
        {
            return;
        }

        if (!type.AllInterfaces.Contains(endpointInterface, SymbolEqualityComparer.Default))
        {
            return;
        }

        if (resultEndpoint is not null && !DerivesFrom(type, resultEndpoint))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                MustDeriveFromResultEndpoint, type.Locations[0], type.Name));
        }
    }

    private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol openGenericBase)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, openGenericBase))
            {
                return true;
            }
        }

        return false;
    }
}
```

- [ ] **Step 9: Add both projects to the solution**

```bash
dotnet sln Shokunin.sln add tools/analyzers/Shokunin.Analyzers/Shokunin.Analyzers.csproj
dotnet sln Shokunin.sln add tools/analyzers/Shokunin.Analyzers.Tests/Shokunin.Analyzers.Tests.csproj
```

- [ ] **Step 10: Run the tests to verify they pass**

Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1`

Expected: 4 passed.

If `Endpoint_outside_a_module_assembly_is_not_reported` fails, the solution transform is not applying — confirm `WithAssemblyName` is on the transform, not on `TestState`.

- [ ] **Step 11: Commit**

```bash
git add Directory.Packages.props Shokunin.sln tools/analyzers
git commit -m "feat(analyzers): SK0001 requires module endpoints to derive from ResultEndpoint"
```

---

### Task 2: SK0002, the analyzer's own liveness

**Files:**
- Modify: `tools/analyzers/Shokunin.Analyzers/EndpointContractAnalyzer.cs`
- Test: `tools/analyzers/Shokunin.Analyzers.Tests/Sk0002Tests.cs`

**Interfaces:**
- Consumes: `EndpointContractAnalyzer` and `AnalyzerTestHarness` from Task 1.
- Produces: no new public surface. Adds a `CompilationEnd` diagnostic path inside the existing analyzer.

Why this rule exists: if `Shokunin.Web` is dropped from a module's references, or `ResultEndpoint` is renamed, `resultEndpoint` resolves to null and SK0001 silently checks nothing. The build stays green and the gate is gone. SK0002 makes that state a build failure.

- [ ] **Step 1: Write the failing tests**

Create `tools/analyzers/Shokunin.Analyzers.Tests/Sk0002Tests.cs`. Note these tests declare only the FastEndpoints stubs, deliberately omitting `Shokunin.Web.ResultEndpoint`, so they cannot use `AnalyzerTestHarness.Stubs` wholesale.

```csharp
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0002Tests
{
    private const string FastEndpointsOnly = """
        namespace FastEndpoints
        {
            public interface IEndpoint { }
            public abstract class BaseEndpoint : IEndpoint
            {
                public void Get(string route) { }
                public abstract void Configure();
            }
            public abstract class Endpoint<TRequest, TResponse> : BaseEndpoint { }
        }
        """;

    private static async Task Run(string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<EndpointContractAnalyzer, DefaultVerifier>
        {
            TestCode = FastEndpointsOnly + "\n" + source,
        };
        test.ExpectedDiagnostics.AddRange(expected);
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName("Shokunin.Modules.Sample").Solution);
        await test.RunAsync();
    }

    [Fact]
    public async Task Endpoints_present_but_ResultEndpoint_missing_fails_the_build()
    {
        const string source = """
            using FastEndpoints;

            internal sealed class SomeEndpoint : Endpoint<object, object>
            {
                public override void Configure() { Get("/v1/things"); }
            }
            """;

        await Run(
            source,
            new DiagnosticResult("SK0002", DiagnosticSeverity.Error)
                .WithArguments("Shokunin.Web.ResultEndpoint`2"));
    }

    [Fact]
    public async Task No_endpoints_declared_means_no_SK0002()
    {
        const string source = """
            internal sealed class NotAnEndpoint { }
            """;

        await Run(source);
    }
}
```

`SK0002` is reported with `Location.None`, so the expectation carries no `WithLocation`.

- [ ] **Step 2: Run the tests to verify they fail**

Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests --filter Sk0002Tests -maxcpucount:1`

Expected: `Endpoints_present_but_ResultEndpoint_missing_fails_the_build` FAILS — no SK0002 is reported.

- [ ] **Step 3: Implement SK0002**

In `EndpointContractAnalyzer.cs`, replace the body of `OnCompilationStart` after the `endpointInterface` null check, and change `InspectType`'s signature to record that an endpoint was seen:

```csharp
        var resultEndpoint = context.Compilation.GetTypeByMetadataName(ResultEndpointMetadataName);

        // Shared across concurrent symbol callbacks (EnableConcurrentExecution is on), so this is a
        // boxed int mutated with Interlocked rather than a bool field.
        var sawEndpoint = new StrongBox<int>(0);

        context.RegisterSymbolAction(
            symbolContext => InspectType(symbolContext, endpointInterface, resultEndpoint, sawEndpoint),
            SymbolKind.NamedType);

        if (resultEndpoint is null)
        {
            context.RegisterCompilationEndAction(endContext =>
            {
                if (Volatile.Read(ref sawEndpoint.Value) == 1)
                {
                    endContext.ReportDiagnostic(Diagnostic.Create(
                        AnalyzerNotWired, Location.None, ResultEndpointMetadataName));
                }
            });
        }
```

Add `using System.Runtime.CompilerServices;` and `using System.Threading;` to the file's usings.

In `InspectType`, add the parameter and set the flag immediately after confirming the type is an endpoint:

```csharp
    private static void InspectType(
        SymbolAnalysisContext context,
        INamedTypeSymbol endpointInterface,
        INamedTypeSymbol? resultEndpoint,
        StrongBox<int> sawEndpoint)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || type.IsAbstract)
        {
            return;
        }

        if (!type.AllInterfaces.Contains(endpointInterface, SymbolEqualityComparer.Default))
        {
            return;
        }

        Interlocked.Exchange(ref sawEndpoint.Value, 1);

        if (resultEndpoint is not null && !DerivesFrom(type, resultEndpoint))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                MustDeriveFromResultEndpoint, type.Locations[0], type.Name));
        }
    }
```

- [ ] **Step 4: Run all analyzer tests**

Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1`

Expected: 6 passed. Task 1's four tests must still pass — the `Verify` harness declares `ResultEndpoint`, so SK0002 stays quiet there.

- [ ] **Step 5: Commit**

```bash
git add tools/analyzers
git commit -m "feat(analyzers): SK0002 fails the build when ResultEndpoint cannot be resolved"
```

---

### Task 3: SK0003, versioned route literals

**Files:**
- Modify: `tools/analyzers/Shokunin.Analyzers/EndpointContractAnalyzer.cs`
- Test: `tools/analyzers/Shokunin.Analyzers.Tests/Sk0003Tests.cs`

**Interfaces:**
- Consumes: `EndpointContractAnalyzer`, `AnalyzerTestHarness` from Task 1.
- Produces: no new public surface.

This rule is the counterweight to having no global route prefix. It inspects the endpoint type's own `Configure` method syntactically — matching the FastEndpoints route methods by name rather than by resolved symbol, which keeps the rule inside the existing symbol walk and needs no semantic model.

- [ ] **Step 1: Write the failing tests**

Create `tools/analyzers/Shokunin.Analyzers.Tests/Sk0003Tests.cs`:

```csharp
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0003Tests
{
    [Fact]
    public async Task Versioned_literal_route_is_accepted()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure()
                {
                    Get("/v1/instances/{id}");
                    AllowAnonymous();
                }
            }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task Double_digit_version_is_accepted()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() { Post("/v12/things"); }
            }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task Unversioned_route_is_reported()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class BadEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() { Get({|#0:"/instances/{id}"|}); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            new DiagnosticResult("SK0003", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("Get"));
    }

    [Fact]
    public async Task Non_literal_route_is_reported()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class BadEndpoint : ResultEndpoint<object, object>
            {
                private const string Route = "/v1/things";
                public override void Configure() { Get({|#0:Route|}); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            new DiagnosticResult("SK0003", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("Get"));
    }

    [Fact]
    public async Task Every_route_in_a_Routes_call_is_checked()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class BadEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() { Routes("/v1/a", {|#0:"/b"|}); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            new DiagnosticResult("SK0003", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("Routes"));
    }

    [Fact]
    public async Task Non_route_calls_in_Configure_are_ignored()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure()
                {
                    Get("/v1/things");
                    AllowAnonymous();
                }
            }
            """;

        await AnalyzerTestHarness.Verify(source);
    }
}
```

- [ ] **Step 2: Run the tests to verify they fail**

Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests --filter Sk0003Tests -maxcpucount:1`

Expected: the three reporting tests FAIL — no SK0003 is produced. The three accepting tests pass vacuously.

- [ ] **Step 3: Implement SK0003**

In `EndpointContractAnalyzer.cs`, add these usings: `using System.Text.RegularExpressions;`, `using Microsoft.CodeAnalysis.CSharp;`, `using Microsoft.CodeAnalysis.CSharp.Syntax;`.

Add the two static members near the top of the class:

```csharp
    private const string ConfigureMethodName = "Configure";

    /// <summary>A route must begin with a version segment: "/v1/", "/v12/". Anchored, so a version
    /// appearing anywhere else in the path does not satisfy it.</summary>
    private static readonly Regex VersionSegment = new(@"^/v[0-9]+/", RegexOptions.Compiled);

    /// <summary>The FastEndpoints route-declaring methods. Matched by name inside an endpoint's own
    /// Configure, which is precise enough here: these names are only in scope on an endpoint base.</summary>
    private static readonly ImmutableHashSet<string> RouteMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal, "Get", "Post", "Put", "Patch", "Delete", "Routes");
```

Then, at the end of `InspectType` (after the SK0001 report), add the route scan:

```csharp
        InspectRoutes(context, type);
```

And add these two methods to the class:

```csharp
    private static void InspectRoutes(SymbolAnalysisContext context, INamedTypeSymbol type)
    {
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(context.CancellationToken) is not TypeDeclarationSyntax declaration)
            {
                continue;
            }

            var configure = declaration.Members
                .OfType<MethodDeclarationSyntax>()
                .FirstOrDefault(m => m.Identifier.ValueText == ConfigureMethodName);

            if (configure is null)
            {
                continue;
            }

            foreach (var invocation in configure.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var methodName = invocation.Expression switch
                {
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    _ => null,
                };

                if (methodName is null || !RouteMethods.Contains(methodName))
                {
                    continue;
                }

                foreach (var argument in invocation.ArgumentList.Arguments)
                {
                    ReportIfNotVersionedLiteral(context, argument, methodName);
                }
            }
        }
    }

    private static void ReportIfNotVersionedLiteral(
        SymbolAnalysisContext context, ArgumentSyntax argument, string methodName)
    {
        var literal = argument.Expression as LiteralExpressionSyntax;
        var route = literal?.Token.ValueText;

        // A non-literal route cannot be read here, and a rule that waves through what it cannot
        // verify is not a rule. Both cases report; the message tells the author to use a literal.
        if (route is null || !VersionSegment.IsMatch(route))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                RouteMissingVersion, argument.GetLocation(), methodName));
        }
    }
```

Note that `literal?.Token.ValueText` returns null both when the argument is not a literal and when it is a non-string literal, and either case reports, which is the intended behavior.

- [ ] **Step 4: Run all analyzer tests**

Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1`

Expected: 12 passed.

- [ ] **Step 5: Commit**

```bash
git add tools/analyzers
git commit -m "feat(analyzers): SK0003 requires every endpoint route to be a versioned literal"
```

---

### Task 4: Wire the analyzer and bring the existing endpoint into contract

**Files:**
- Create: `service/src/Directory.Build.props`
- Modify: `service/src/Shokunin.Modules.Workflows/Transport/GetInstanceStatusEndpoint.cs`
- Modify: `service/tests/Shokunin.IntegrationTests/TriageWorkflowTests.cs:105`

**Interfaces:**
- Consumes: `EndpointContractAnalyzer` from Tasks 1–3.
- Produces: `InstanceStatusResponse` gains a `JsonElement? Data` shaped as real JSON rather than a string; the route becomes `/v1/instances/{id}`.

This is where the analyzer meets the tree it was written against. Expect a red build in the middle of this task; that is the proof the gate works.

- [ ] **Step 1: Attach the analyzer to service projects only**

Create `service/src/Directory.Build.props`:

```xml
<Project>
  <!-- Inherits the repository root Directory.Build.props automatically (MSBuild walks up until a
       file sets TreatAsLocalProperty/InitialTargets or reaches the drive root; nothing here stops
       that walk). Scoped to service/src deliberately: the endpoint contract has nothing to say
       about the engine libraries under engine/, and attaching the analyzer at the repository root
       would run it against every one of them. -->
  <Import Project="$([MSBuild]::GetPathOfFileAbove($(MSBuildThisFileDirectory)..\..\))" Condition="false" />
  <ItemGroup>
    <ProjectReference Include="$(MSBuildThisFileDirectory)..\..\tools\analyzers\Shokunin.Analyzers\Shokunin.Analyzers.csproj"
                      OutputItemType="Analyzer"
                      ReferenceOutputAssembly="false" />
  </ItemGroup>
</Project>
```

Delete the `<Import ... Condition="false" />` line before committing — it is a no-op placeholder and MSBuild's implicit walk-up already handles inheritance. It is shown here only so the reader knows inheritance was considered and is automatic. If the root properties are missing after adding this file, add `<Import Project="$([MSBuild]::GetPathOfFileAbove($(MSBuildThisFileDirectory)))" />` as the first element instead.

- [ ] **Step 2: Build and watch it fail**

Run: `dotnet build Shokunin.sln -maxcpucount:1`

Expected: FAIL with `SK0003` on `service/src/Shokunin.Modules.Workflows/Transport/GetInstanceStatusEndpoint.cs` — the route `"/instances/{id}"` has no version segment. `SK0001` should not fire, because that endpoint already derives from `ResultEndpoint`.

If the build passes, the analyzer is not attached. Confirm `OutputItemType="Analyzer"` and `ReferenceOutputAssembly="false"` are both present, and that the analyzer project built for `netstandard2.0`.

- [ ] **Step 3: Update the failing integration test first**

In `service/tests/Shokunin.IntegrationTests/TriageWorkflowTests.cs`, change line 105 from `$"/instances/{instanceId}"` to `$"/v1/instances/{instanceId}"`.

Add a new test to the same file asserting the old route is gone, which is what proves the version segment is real rather than additive:

```csharp
        [Fact]
        public async Task Unversioned_instance_route_is_not_served()
        {
            await using var factory = new SkeletonAppFactory();
            await ((IAsyncLifetime)factory).InitializeAsync();
            var client = factory.CreateClient();

            var response = await client.GetAsync("/instances/does-not-matter");

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
```

Match the surrounding file's existing fixture and lifetime style; if `TriageWorkflowTests` already holds a shared factory, reuse it rather than constructing a second one, since only one `SkeletonAppFactory` may be live at a time (its remarks explain why).

- [ ] **Step 4: Fix the endpoint**

Rewrite `service/src/Shokunin.Modules.Workflows/Transport/GetInstanceStatusEndpoint.cs`. Two changes: the versioned route, and `Data` as real JSON instead of a stringified `JObject`, which ADR-0027 forbids as a wire shape.

```csharp
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Shokunin.SharedKernel;
using Shokunin.Web;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Modules.Workflows.Transport;

public sealed class GetInstanceRequest
{
    public string Id { get; set; } = "";
}

public sealed class InstanceStatusResponse
{
    public string InstanceId { get; set; } = "";
    public string Status { get; set; } = "";

    /// <summary>The instance's workflow data as JSON, not as a string containing JSON. A caller
    /// should not have to parse a field twice, and a stringified payload is invisible to the
    /// generated client's types.</summary>
    public JsonElement? Data { get; set; }
}

internal sealed class GetInstanceStatusEndpoint(IPersistenceProvider persistence)
    : ResultEndpoint<GetInstanceRequest, InstanceStatusResponse>
{
    public override void Configure()
    {
        Get("/v1/instances/{id}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(GetInstanceRequest req, CancellationToken ct)
    {
        // Observed against the Mongo persistence provider: GetWorkflowInstance does not return
        // null for an unrecognized id, it throws InvalidOperationException ("Sequence contains no
        // elements") from its internal single-document lookup. Map that to NotFound rather than
        // letting it surface as a 500 -- an unknown instance id is a routine client-facing
        // condition, not a server fault.
        WorkflowInstance? instance;
        try
        {
            instance = await persistence.GetWorkflowInstance(req.Id);
        }
        catch (InvalidOperationException)
        {
            instance = null;
        }

        Result<InstanceStatusResponse> result = instance is null
            ? Error.NotFound($"instance {req.Id} not found")
            : new InstanceStatusResponse
            {
                InstanceId = instance.Id,
                Status = instance.Status.ToString(),
                Data = ToJsonElement(instance.Data as JObject),
            };
        await SendResultAsync(result, r => r, ct);
    }

    /// <summary>Workflow data is a Newtonsoft JObject (ADR-0003) and the response is serialized by
    /// System.Text.Json, so the two are bridged once, here, rather than by putting Newtonsoft on
    /// the wire path.</summary>
    private static JsonElement? ToJsonElement(JObject? data) =>
        data is null ? null : JsonDocument.Parse(data.ToString(Newtonsoft.Json.Formatting.None)).RootElement.Clone();
}
```

`RootElement.Clone()` is required: the `JsonDocument` is disposed when it goes out of scope and an un-cloned `JsonElement` would then reference freed memory.

- [ ] **Step 5: Run the tests**

Run: `dotnet test Shokunin.sln -maxcpucount:1`

Expected: PASS, including the new `Unversioned_instance_route_is_not_served`. If `TriageWorkflowTests` fails deserializing `StatusResponse`, that test's local response record needs its `Data` member updated or dropped — it only reads `Status`.

- [ ] **Step 6: Commit**

```bash
git add service/src/Directory.Build.props service/src/Shokunin.Modules.Workflows service/tests
git commit -m "feat(transport): version the instance route and enforce the endpoint contract at build"
```

---

### Task 5: One error contract

**Files:**
- Create: `service/src/Shokunin.Web/FallbackExceptionHandler.cs`
- Create: `service/tests/Shokunin.Modules.TestSupport/Shokunin.Modules.TestSupport.csproj`
- Create: `service/tests/Shokunin.Modules.TestSupport/TestSupportModule.cs`
- Create: `service/tests/Shokunin.Modules.TestSupport/Transport/ThrowingEndpoint.cs`
- Create: `service/tests/Shokunin.Modules.TestSupport/Transport/EchoEndpoint.cs`
- Modify: `service/src/Shokunin.Host/Program.cs`
- Modify: `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`
- Modify: `Shokunin.sln`
- Test: `service/tests/Shokunin.IntegrationTests/ErrorContractTests.cs`

**Interfaces:**
- Consumes: `ResultEndpoint<TRequest, TResponse>` and `Error`/`Result<T>` from `Shokunin.SharedKernel`.
- Produces: `Shokunin.Web.FallbackExceptionHandler`, an `IExceptionHandler`. Test-support endpoints at `POST /v1/__test/echo` (validated request, for the 400 shape) and `GET /v1/__test/throw` (for the 500 shape). `EchoRequest { string Name }`, `EchoResponse { string Name, string? Actor }`. The `Actor` member is populated in Task 6 and is `null` until then.

- [ ] **Step 1: Write the failing tests**

Create `service/tests/Shokunin.IntegrationTests/ErrorContractTests.cs`:

```csharp
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

public class ErrorContractTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public async Task InitializeAsync() => await ((IAsyncLifetime)_factory).InitializeAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task A_modeled_not_found_is_problem_details()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/v1/instances/no-such-instance");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task A_validation_failure_is_problem_details()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/v1/__test/echo", new { name = "" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task An_unhandled_exception_is_problem_details_and_leaks_nothing()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/v1/__test/throw");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        body.Should().Contain("correlationId");
        body.Should().NotContain("deliberate test failure");
        body.Should().NotContain("Exception");
        body.Should().NotContain("at Shokunin");
    }
}
```

- [ ] **Step 2: Run the tests to verify they fail**

Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter ErrorContractTests -maxcpucount:1`

Expected: all three FAIL. The first returns `application/json` rather than `application/problem+json`; the other two 404, because the test-support endpoints do not exist.

- [ ] **Step 3: Create the test-support module project**

Create `service/tests/Shokunin.Modules.TestSupport/Shokunin.Modules.TestSupport.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <!-- Named Shokunin.Modules.* on purpose: Shokunin.Host's ModuleDiscovery finds module assemblies
       by scanning DependencyContext for that prefix, so this project is discovered automatically in
       any process that references it. Only Shokunin.IntegrationTests does, so it is absent from the
       deployed host's dependency graph entirely and no production code knows it exists.
       It IS therefore subject to SK0001 and SK0003, which is deliberate -- the endpoints here
       demonstrate the contract rather than being exempt from it. Never reference this from
       Shokunin.Host. -->
  <PropertyGroup>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <PackageReference Include="FastEndpoints" />
    <ProjectReference Include="..\..\src\Shokunin.SharedKernel\Shokunin.SharedKernel.csproj" />
    <ProjectReference Include="..\..\src\Shokunin.Web\Shokunin.Web.csproj" />
  </ItemGroup>
</Project>
```

Note this project sits under `service/tests/`, so `service/src/Directory.Build.props` does **not** apply to it and the analyzer will not run over it. That is acceptable: its endpoints are hand-written to the contract and Task 10's README records the gap. Do not move the project under `service/src/` to gain analyzer coverage — that would put test-only endpoints one careless `ProjectReference` away from the deployed host.

- [ ] **Step 4: Add the module registration**

Create `service/tests/Shokunin.Modules.TestSupport/TestSupportModule.cs`:

```csharp
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.TestSupport;

/// <summary>Registers nothing. It exists so ModuleDiscovery treats this assembly as a module and
/// hands it to FastEndpoints, which is the whole reason the endpoints here are reachable.</summary>
internal sealed class TestSupportModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
    }
}
```

- [ ] **Step 5: Add the throwing endpoint**

Create `service/tests/Shokunin.Modules.TestSupport/Transport/ThrowingEndpoint.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using FastEndpoints;
using Shokunin.Web;

namespace Shokunin.Modules.TestSupport.Transport;

public sealed class ThrowRequest
{
}

public sealed class ThrowResponse
{
    public string Never { get; set; } = "";
}

/// <summary>Proves the unhandled-exception path returns one ProblemDetails shape and leaks nothing.
/// There is no production endpoint that can be made to throw on demand, and a pipeline guarantee
/// asserted only in a unit test is a guarantee about a mock.</summary>
internal sealed class ThrowingEndpoint : ResultEndpoint<ThrowRequest, ThrowResponse>
{
    public override void Configure()
    {
        Get("/v1/__test/throw");
        AllowAnonymous();
    }

    public override Task HandleAsync(ThrowRequest req, CancellationToken ct) =>
        throw new InvalidOperationException("deliberate test failure");
}
```

- [ ] **Step 6: Add the echo endpoint and its validator**

Create `service/tests/Shokunin.Modules.TestSupport/Transport/EchoEndpoint.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using FastEndpoints;
using FluentValidation;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.TestSupport.Transport;

public sealed class EchoRequest
{
    public string Name { get; set; } = "";
}

public sealed class EchoResponse
{
    public string Name { get; set; } = "";

    /// <summary>Populated from ICurrentUser in Task 6; null until then.</summary>
    public string? Actor { get; set; }
}

/// <summary>Carries a validator so the 400 path has something to reject, and echoes the resolved
/// actor so the ICurrentUser seam is observable over HTTP rather than only through DI.</summary>
internal sealed class EchoValidator : Validator<EchoRequest>
{
    public EchoValidator()
    {
        RuleFor(x => x.Name).NotEmpty();
    }
}

internal sealed class EchoEndpoint : ResultEndpoint<EchoRequest, EchoResponse>
{
    public override void Configure()
    {
        Post("/v1/__test/echo");
        AllowAnonymous();
    }

    public override async Task HandleAsync(EchoRequest req, CancellationToken ct)
    {
        Result<EchoResponse> result = new EchoResponse { Name = req.Name };
        await SendResultAsync(result, r => r, ct);
    }
}
```

`FluentValidation` and `Validator<T>` both come from the `FastEndpoints` package; no extra `PackageReference` is needed.

- [ ] **Step 7: Write the fallback exception handler**

Create `service/src/Shokunin.Web/FallbackExceptionHandler.cs`:

```csharp
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Shokunin.Web;

/// <summary>The terminal handler for anything that was not an expected failure. Expected failures
/// travel as Result/Error and are mapped by ResultEndpoint; reaching here means a genuine fault.
/// The caller gets a correlation id and nothing else -- no message, no stack frame, no inner
/// exception -- because to a caller you do not control those are a security finding rather than a
/// courtesy. The detail stays in the log, tied to the same id.</summary>
public sealed class FallbackExceptionHandler(ILogger<FallbackExceptionHandler> log) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext ctx, Exception ex, CancellationToken ct)
    {
        var correlationId = ctx.TraceIdentifier;
        log.LogError(ex, "Unhandled exception {CorrelationId}", correlationId);

        await Results.Problem(
            title: "An unexpected error occurred.",
            statusCode: StatusCodes.Status500InternalServerError,
            extensions: new Dictionary<string, object?> { ["correlationId"] = correlationId }
        ).ExecuteAsync(ctx);

        return true;
    }
}
```

Add `<FrameworkReference Include="Microsoft.AspNetCore.App" />` to `service/src/Shokunin.Web/Shokunin.Web.csproj` if it is not already present — `IExceptionHandler` and `Results` live in the ASP.NET Core shared framework.

- [ ] **Step 8: Wire it into the host**

In `service/src/Shokunin.Host/Program.cs`, add after the health-checks registration and before `builder.Build()`:

```csharp
// One error contract for every failure class: FastEndpoints validation 400s, ResultEndpoint's
// modeled 404/400/409, and the fallback 500 all serialize as ProblemDetails, so a caller writes
// one parser instead of three.
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<FallbackExceptionHandler>();
```

Add `using Shokunin.Web;` to the file's usings.

Then change the FastEndpoints activation. Replace:

```csharp
if (endpointAssemblies.Length > 0)
{
    app.UseFastEndpoints();
}
```

with:

```csharp
app.UseExceptionHandler();
if (endpointAssemblies.Length > 0)
{
    app.UseFastEndpoints(c => c.Errors.UseProblemDetails());
}
```

`app.UseExceptionHandler()` goes outside the endpoint guard: an unhandled exception can come from anywhere in the pipeline, not only from an endpoint.

- [ ] **Step 9: Reference the test-support module and add it to the solution**

In `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`, add to the `ProjectReference` group:

```xml
    <!-- Test-only endpoints, discovered by ModuleDiscovery in this test host only. See the project's
         own csproj remarks for why it is named Shokunin.Modules.* and must never be referenced by
         Shokunin.Host. -->
    <ProjectReference Include="..\Shokunin.Modules.TestSupport\Shokunin.Modules.TestSupport.csproj" />
```

```bash
dotnet sln Shokunin.sln add service/tests/Shokunin.Modules.TestSupport/Shokunin.Modules.TestSupport.csproj
```

- [ ] **Step 10: Run the tests**

Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter ErrorContractTests -maxcpucount:1`

Expected: 3 passed.

If `An_unhandled_exception_is_problem_details_and_leaks_nothing` sees a 500 with a plain body rather than ProblemDetails, check that `app.UseExceptionHandler()` is registered before `app.UseFastEndpoints`.

- [ ] **Step 11: Run the whole suite**

Run: `dotnet test Shokunin.sln -maxcpucount:1`

Expected: PASS.

- [ ] **Step 12: Commit**

```bash
git add service Shokunin.sln
git commit -m "feat(transport): one ProblemDetails contract across validation, modeled, and unhandled failures"
```

---

### Task 6: The ambient caller

**Files:**
- Create: `service/src/Shokunin.SharedKernel/ICurrentUser.cs`
- Create: `service/src/Shokunin.Host/Security/SecurityOptions.cs`
- Create: `service/src/Shokunin.Host/Security/AnonymousCurrentUser.cs`
- Create: `service/src/Shokunin.Host/Security/HeaderCurrentUser.cs`
- Modify: `service/src/Shokunin.Host/Program.cs`
- Modify: `service/src/Shokunin.Host/appsettings.Development.json`
- Modify: `service/tests/Shokunin.Modules.TestSupport/Transport/EchoEndpoint.cs`
- Modify: `service/tests/Shokunin.IntegrationTests/SkeletonAppFactory.cs`
- Test: `service/tests/Shokunin.IntegrationTests/CurrentUserTests.cs`

**Interfaces:**
- Consumes: the `EchoEndpoint` and `EchoResponse` from Task 5.
- Produces: `Shokunin.SharedKernel.ICurrentUser` with `bool IsAuthenticated`, `string? Actor`, `IReadOnlySet<string> Scopes`. `SkeletonAppFactory` gains `public bool AllowActorHeader { get; init; }`, settable before `InitializeAsync`, which flows into the host as the `Security__AllowActorHeader` environment variable.

- [ ] **Step 1: Write the failing tests**

Create `service/tests/Shokunin.IntegrationTests/CurrentUserTests.cs`:

```csharp
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

public class CurrentUserTests
{
    private sealed record EchoBody(string Name, string? Actor);

    [Fact]
    public async Task Actor_header_is_ignored_when_the_flag_is_off()
    {
        await using var factory = new SkeletonAppFactory();
        await ((IAsyncLifetime)factory).InitializeAsync();
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/__test/echo")
        {
            Content = JsonContent.Create(new { name = "anything" }),
        };
        request.Headers.Add("X-Shokunin-Actor", "user:mallory");

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadFromJsonAsync<EchoBody>();

        body!.Actor.Should().BeNull();
    }

    [Fact]
    public async Task Actor_header_is_honored_when_the_flag_is_on()
    {
        await using var factory = new SkeletonAppFactory { AllowActorHeader = true };
        await ((IAsyncLifetime)factory).InitializeAsync();
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/__test/echo")
        {
            Content = JsonContent.Create(new { name = "anything" }),
        };
        request.Headers.Add("X-Shokunin-Actor", "user:pm");

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadFromJsonAsync<EchoBody>();

        body!.Actor.Should().Be("user:pm");
    }
}
```

These two tests must not run concurrently with each other or with any other `SkeletonAppFactory` test, because the factory sets process-global environment variables. The repository's `xunit.runner.json` already disables collection parallelism, which is what guarantees that; do not remove it.

- [ ] **Step 2: Run the tests to verify they fail**

Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter CurrentUserTests -maxcpucount:1`

Expected: compilation failure — `SkeletonAppFactory` has no `AllowActorHeader`, and `EchoBody.Actor` is always null anyway.

- [ ] **Step 3: Add the abstraction**

Create `service/src/Shokunin.SharedKernel/ICurrentUser.cs`:

```csharp
using System.Collections.Generic;

namespace Shokunin.SharedKernel;

/// <summary>The caller, as a module sees it: a small shape, deliberately not a ClaimsPrincipal, so
/// HTTP and claims never leak into a module. The host owns the single implementation that knows
/// where identity came from.</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }

    /// <summary>The value written to a statechart TransitionRecord's By field, for example
    /// "user:pm" or "svc:kata-runner". Null when the caller is unauthenticated, which is honest:
    /// an unattributed transition is better than one attributed to whatever the body claimed.</summary>
    string? Actor { get; }

    IReadOnlySet<string> Scopes { get; }
}
```

- [ ] **Step 4: Add the host implementations**

Create `service/src/Shokunin.Host/Security/SecurityOptions.cs`:

```csharp
namespace Shokunin.Host.Security;

/// <summary>Bound from the "Security" configuration section.</summary>
public sealed class SecurityOptions
{
    /// <summary>Development affordance ONLY. When true, the host trusts an X-Shokunin-Actor request
    /// header as the caller's identity, so a statechart's transition log is readable while the API
    /// is being driven by hand before authentication exists. Defaults to false, and must stay false
    /// in any deployed environment: a trusted identity header with no authentication in front of it
    /// lets any caller claim to be anyone. Delete this option, HeaderCurrentUser, and the
    /// appsettings.Development.json entry when the authentication slice lands (ADR-0027).</summary>
    public bool AllowActorHeader { get; set; }
}
```

Create `service/src/Shokunin.Host/Security/AnonymousCurrentUser.cs`:

```csharp
using System.Collections.Generic;
using Shokunin.SharedKernel;

namespace Shokunin.Host.Security;

/// <summary>The default until authentication lands: nobody is authenticated and nothing is
/// attributed. Endpoints depend on ICurrentUser from day one, so the swap to a real implementation
/// is one registration in Program.cs and touches no endpoint.</summary>
internal sealed class AnonymousCurrentUser : ICurrentUser
{
    public bool IsAuthenticated => false;

    public string? Actor => null;

    public IReadOnlySet<string> Scopes { get; } = new HashSet<string>();
}
```

Create `service/src/Shokunin.Host/Security/HeaderCurrentUser.cs`:

```csharp
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Shokunin.SharedKernel;

namespace Shokunin.Host.Security;

/// <summary>Reads the caller's identity from a request header. Registered only when
/// SecurityOptions.AllowActorHeader is true, which is a development-only setting -- when it is
/// false this type is not in the container at all, so the header cannot be read even by accident.
/// Still reports IsAuthenticated false: a header is an attribution, not an authentication, and
/// saying otherwise would be the lie the whole seam exists to avoid.</summary>
internal sealed class HeaderCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    public const string HeaderName = "X-Shokunin-Actor";

    public bool IsAuthenticated => false;

    public string? Actor =>
        accessor.HttpContext?.Request.Headers.TryGetValue(HeaderName, out var values) == true
        && values.Count > 0
        && !string.IsNullOrWhiteSpace(values[0])
            ? values[0]
            : null;

    public IReadOnlySet<string> Scopes { get; } = new HashSet<string>();
}
```

- [ ] **Step 5: Register in the host**

In `service/src/Shokunin.Host/Program.cs`, add `using Shokunin.Host.Security;` and `using Shokunin.SharedKernel;`, then add before `builder.Build()`:

```csharp
// The caller reaches a module as an ambient abstraction, never as HttpContext (jig ADR-0005,
// Shokunin ADR-0027). Scoped, because the header implementation reads the current request.
builder.Services.AddOptions<SecurityOptions>().BindConfiguration("Security");
builder.Services.AddHttpContextAccessor();

var allowActorHeader = builder.Configuration.GetValue<bool>("Security:AllowActorHeader");
if (allowActorHeader)
{
    // Development only. Registering the implementation conditionally, rather than having one
    // implementation branch on the flag, means the header-reading code is not in the container at
    // all in a deployed host.
    builder.Services.AddScoped<ICurrentUser, HeaderCurrentUser>();
}
else
{
    builder.Services.AddScoped<ICurrentUser, AnonymousCurrentUser>();
}
```

The eager `GetValue` read matches the existing pre-`Build()` configuration contract this file already documents for `Workflows:ConnectionString`, which is why `SkeletonAppFactory` must pass the setting as an environment variable rather than through `ConfigureAppConfiguration`.

In `service/src/Shokunin.Host/appsettings.Development.json`, add the section:

```json
{
  "Workflows": {
    "ConnectionString": "Host=localhost;Port=5432;Database=shokunin;Username=postgres;Password=postgres"
  },
  "Security": {
    "AllowActorHeader": true
  }
}
```

- [ ] **Step 6: Echo the actor**

In `service/tests/Shokunin.Modules.TestSupport/Transport/EchoEndpoint.cs`, inject `ICurrentUser` and populate the response:

```csharp
internal sealed class EchoEndpoint(ICurrentUser currentUser) : ResultEndpoint<EchoRequest, EchoResponse>
{
    public override void Configure()
    {
        Post("/v1/__test/echo");
        AllowAnonymous();
    }

    public override async Task HandleAsync(EchoRequest req, CancellationToken ct)
    {
        Result<EchoResponse> result = new EchoResponse { Name = req.Name, Actor = currentUser.Actor };
        await SendResultAsync(result, r => r, ct);
    }
}
```

- [ ] **Step 7: Let the factory set the flag**

In `service/tests/Shokunin.IntegrationTests/SkeletonAppFactory.cs`, add the property and extend `EnvVars`:

```csharp
    /// <summary>Set before InitializeAsync to boot the host with the development actor header
    /// enabled. Process-global like every other setting here, so the same one-live-factory rule
    /// applies (see this type's remarks).</summary>
    public bool AllowActorHeader { get; init; }
```

```csharp
    private Dictionary<string, string?> EnvVars => new()
    {
        ["Workflows__ConnectionString"] = ConnectionString,
        ["Security__AllowActorHeader"] = AllowActorHeader ? "true" : "false",
    };
```

Setting the variable explicitly to `"false"` rather than omitting it matters: these are process-global and a previous test's `"true"` would otherwise leak into the next factory.

Confirm the existing teardown clears every key in `EnvVars`; if it does not, add a `DisposeAsync` that sets each to null.

- [ ] **Step 8: Run the tests**

Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter CurrentUserTests -maxcpucount:1`

Expected: 2 passed.

- [ ] **Step 9: Run the whole suite**

Run: `dotnet test Shokunin.sln -maxcpucount:1`

Expected: PASS. `ValidateScopes` and `ValidateOnBuild` are on, so a lifetime mistake in the new registrations fails the boot rather than misbehaving quietly.

- [ ] **Step 10: Commit**

```bash
git add service
git commit -m "feat(security): ICurrentUser ambient caller seam with an anonymous default"
```

---

### Task 7: OpenAPI document and explorer

**Files:**
- Modify: `Directory.Packages.props`
- Modify: `service/src/Shokunin.Web/Shokunin.Web.csproj`
- Modify: `service/src/Shokunin.Host/Shokunin.Host.csproj`
- Modify: `service/src/Shokunin.Host/Program.cs`
- Test: `service/tests/Shokunin.IntegrationTests/OpenApiDocumentTests.cs`

**Interfaces:**
- Consumes: the endpoints registered in Tasks 4–6.
- Produces: `GET /swagger/v1/swagger.json` serving the OpenAPI document, and the Scalar explorer. Task 8's `dump-spec.ts` depends on that exact path.

- [ ] **Step 1: Write the failing test**

Create `service/tests/Shokunin.IntegrationTests/OpenApiDocumentTests.cs`:

```csharp
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

public class OpenApiDocumentTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public async Task InitializeAsync() => await ((IAsyncLifetime)_factory).InitializeAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task The_document_is_served_and_lists_the_versioned_instance_route()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/swagger/v1/swagger.json");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("paths")
            .TryGetProperty("/v1/instances/{id}", out _).Should().BeTrue();
    }
}
```

- [ ] **Step 2: Run the test to verify it fails**

Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter OpenApiDocumentTests -maxcpucount:1`

Expected: FAIL with 404 — nothing serves the document.

- [ ] **Step 3: Add the packages**

In `Directory.Packages.props`, under the `<!-- Service -->` comment:

```xml
    <!-- The OpenAPI document is generated by FastEndpoints.Swagger rather than .NET's built-in
         OpenAPI package, which pulls a vulnerable Microsoft.OpenApi transitively; generating
         through the endpoint framework keeps that package out of the graph entirely. 8.2.0 matches
         the pinned FastEndpoints version. Scalar 2.17.1 verified as the current stable on
         nuget.org at implementation time. -->
    <PackageVersion Include="FastEndpoints.Swagger" Version="8.2.0" />
    <PackageVersion Include="Scalar.AspNetCore" Version="2.17.1" />
```

Add `<PackageReference Include="FastEndpoints.Swagger" />` and `<PackageReference Include="Scalar.AspNetCore" />` to `service/src/Shokunin.Host/Shokunin.Host.csproj`.

- [ ] **Step 4: Wire the document and explorer**

In `service/src/Shokunin.Host/Program.cs`, add `using FastEndpoints.Swagger;` and `using Scalar.AspNetCore;`.

Change the registration block:

```csharp
if (endpointAssemblies.Length > 0)
{
    builder.Services.AddFastEndpoints(o =>
    {
        o.DisableAutoDiscovery = true;
        o.Assemblies = endpointAssemblies;
    })
    .SwaggerDocument(o => o.DocumentSettings = s =>
    {
        s.Title = "Shokunin API";
        s.Version = "v1";
    });
}
```

And the activation block:

```csharp
app.UseExceptionHandler();
if (endpointAssemblies.Length > 0)
{
    app.UseFastEndpoints(c => c.Errors.UseProblemDetails());
    // Inside the same guard as UseFastEndpoints: the document is generated from the endpoints, so
    // with none registered there is nothing to describe and SwaggerDocument was never called.
    app.UseSwaggerGen();
    app.MapScalarApiReference(o => o.WithOpenApiRoutePattern("/swagger/v1/swagger.json"));
}
```

- [ ] **Step 5: Run the test**

Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter OpenApiDocumentTests -maxcpucount:1`

Expected: PASS.

If the document is served at a different path, read the actual `paths` from the failure output and correct both the route pattern here and the `SPEC_URL` constant in Task 8 — the two must agree.

- [ ] **Step 6: Run the whole suite**

Run: `dotnet test Shokunin.sln -maxcpucount:1`

Expected: PASS.

- [ ] **Step 7: Commit**

```bash
git add Directory.Packages.props service
git commit -m "feat(transport): serve the OpenAPI document and a Scalar explorer"
```

---

### Task 8: Generated client and the drift artifact

**Files:**
- Create: `package.json`
- Create: `openapi-codegen.config.ts`
- Create: `tools/codegen/dump-spec.ts`
- Create: `tools/codegen/openapi.json` (generated, committed)
- Create: `clients/typescript/` (generated, committed)
- Modify: `.gitignore`

**Interfaces:**
- Consumes: `GET /swagger/v1/swagger.json` from Task 7.
- Produces: `bun run codegen`, a deterministic command that rewrites `tools/codegen/openapi.json` and `clients/typescript/`. Task 9's CI job runs it and diffs the result.

**Prerequisite:** Postgres must be running. `docker compose up -d` from the repository root before any step that runs the app.

- [ ] **Step 1: Ignore node_modules**

Add `node_modules/` to `.gitignore`.

- [ ] **Step 2: Create package.json**

```json
{
  "name": "shokunin-tooling",
  "private": true,
  "description": "Bun tooling for the Shokunin repo: OpenAPI-to-TypeScript client codegen and commit linting.",
  "scripts": {
    "dump-spec": "bun run tools/codegen/dump-spec.ts",
    "codegen": "bun run dump-spec && bunx openapi-codegen gen shokunin"
  },
  "devDependencies": {
    "@commitlint/cli": "21.2.1",
    "@commitlint/config-conventional": "21.2.0",
    "@openapi-codegen/cli": "3.1.0",
    "@openapi-codegen/typescript": "11.1.0",
    "@types/bun": "1.3.14"
  }
}
```

Exact versions, no carets: this file feeds a drift gate, and a floating range means CI can regenerate a different client from the same spec and fail for a reason nobody changed.

Run `bun install` and commit the resulting `bun.lock`.

- [ ] **Step 3: Write the spec dump script**

Create `tools/codegen/dump-spec.ts`:

```typescript
#!/usr/bin/env bun
// Boots the built host, pulls its OpenAPI document, and writes it to disk. Only this half is ours;
// turning the document into TypeScript is @openapi-codegen's job.
//
// Requires a running Postgres. Program.cs reads Workflows:ConnectionString eagerly and calls
// EnsureCreated before the web host is built, so the app cannot start without a database. Run
// `docker compose up -d` first; CI supplies a postgres service container. This was chosen over
// giving Program.cs an --export-openapi early exit, which would add a second boot path through the
// most order-sensitive file in the repository.

import { mkdir, writeFile } from "node:fs/promises";
import { dirname } from "node:path";

const PORT = 5199;
const SPEC_URL = `http://localhost:${PORT}/swagger/v1/swagger.json`;
const SPEC_PATH = "tools/codegen/openapi.json";

// UseArtifactsOutput=true in the root Directory.Build.props, so the built host is here and NOT in
// service/src/Shokunin.Host/bin/Release/net10.0/.
const HOST_DLL = "artifacts/bin/Shokunin.Host/release/Shokunin.Host.dll";
const HOST_CWD = "service/src/Shokunin.Host";

async function dumpSpec(): Promise<unknown> {
  const build = Bun.spawnSync(
    ["dotnet", "build", "service/src/Shokunin.Host", "--configuration", "Release", "--nologo"],
    { stdout: "inherit", stderr: "inherit" },
  );
  if (build.exitCode !== 0) throw new Error("the host failed to build");

  // Run the built dll rather than `dotnet run`: `dotnet run` launches the app as a child process
  // that survives proc.kill(), leaving a zombie holding a lock on the build output.
  const dll = `${process.cwd()}/${HOST_DLL}`;
  const proc = Bun.spawn(["dotnet", dll], {
    cwd: HOST_CWD,
    env: {
      ...process.env,
      ASPNETCORE_URLS: `http://localhost:${PORT}`,
      ASPNETCORE_ENVIRONMENT: "Development",
    },
    stdout: "ignore",
    stderr: "inherit",
  });

  try {
    for (let i = 0; i < 60; i++) {
      try {
        const res = await fetch(SPEC_URL);
        if (res.ok) return await res.json();
      } catch {
        // not listening yet
      }
      await Bun.sleep(1000);
    }
    throw new Error(
      "the host did not serve the OpenAPI spec within 60s -- is Postgres running? (docker compose up -d)",
    );
  } finally {
    proc.kill();
    await proc.exited;
  }
}

const spec = await dumpSpec();
await mkdir(dirname(SPEC_PATH), { recursive: true });
// Trailing newline and two-space indent, fixed, so the committed file is byte-stable across runs
// and the CI diff only ever reflects a real contract change.
await writeFile(SPEC_PATH, JSON.stringify(spec, null, 2) + "\n");
console.log(`wrote ${SPEC_PATH}`);
```

- [ ] **Step 4: Configure openapi-codegen**

Create `openapi-codegen.config.ts` at the repository root:

```typescript
import { defineConfig } from "@openapi-codegen/cli";
import { generateSchemaTypes, generateFetchers } from "@openapi-codegen/typescript";

export default defineConfig({
  shokunin: {
    from: {
      source: "file",
      relativePath: "tools/codegen/openapi.json",
    },
    outputDir: "clients/typescript",
    to: async (context) => {
      const filenamePrefix = "shokunin";
      const { schemasFiles } = await generateSchemaTypes(context, { filenamePrefix });
      await generateFetchers(context, { filenamePrefix, schemasFiles });
    },
  },
});
```

- [ ] **Step 5: Generate and inspect**

```bash
docker compose up -d
bun install
bun run codegen
```

Expected: `tools/codegen/openapi.json` exists and contains a `paths` object with `/v1/instances/{id}`, and `clients/typescript/` contains generated `shokunin*.ts` files.

Open the generated client and confirm the `InstanceStatusResponse` type has `data` as an object type rather than `string`. If it is `string`, Task 4's `JsonElement?` change did not take effect and must be fixed before proceeding — a wrong committed client is worse than none, because CI will then defend the wrong shape.

If `bunx openapi-codegen gen shokunin` reports an unknown command or a config-shape error, run `bunx openapi-codegen --help` and correct the invocation and the config to match the installed CLI, then update `package.json` and this step.

- [ ] **Step 6: Prove it is deterministic**

```bash
bun run codegen
git status --short
```

Expected: no changes. If the second run produces a diff, the generator is emitting a timestamp or an unstable key order; find it and pin it before committing, because a non-deterministic generator makes the CI gate fail at random and the gate will be deleted within a week.

- [ ] **Step 7: Commit**

```bash
git add .gitignore package.json bun.lock openapi-codegen.config.ts tools/codegen clients
git commit -m "feat(codegen): generate the typed client from the API's own OpenAPI document"
```

---

### Task 9: CI

**Files:**
- Create: `commitlint.config.js`
- Create: `.github/workflows/ci.yml`

**Interfaces:**
- Consumes: `bun run codegen` from Task 8, the analyzer from Tasks 1–3, the test suite throughout.
- Produces: three required checks on every pull request.

- [ ] **Step 1: Add the commitlint config**

Create `commitlint.config.js`:

```javascript
// Conventional Commits, checked on every pull request. The config package is a real devDependency
// in package.json -- a lint gate referencing a package nobody installed fails red on every pull
// request, which is worse than no gate at all.
module.exports = { extends: ["@commitlint/config-conventional"] };
```

- [ ] **Step 2: Add the workflow**

Create `.github/workflows/ci.yml`:

```yaml
name: ci

on:
  push:
    branches: [main]
  pull_request:

jobs:
  build-test:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with:
          # global.json pins 10.0.102; setup-dotnet honors it, and this is the roll-forward window.
          dotnet-version: '10.0.x'
      - run: dotnet restore Shokunin.sln
      # The build runs the Roslyn analyzers, so SK0001-SK0003 are enforced here for free.
      - run: dotnet build Shokunin.sln --no-restore --configuration Release -maxcpucount:1
      # -maxcpucount:1 is load-bearing, not tidiness. Without it `dotnet test` on the solution
      # launches one vstest invocation per test project via MSBuild's own parallelism, and the
      # engine's Mongo-backed tests contend with the service's Testcontainers-backed integration
      # tests. Reproduced as 1 failure in 18 solution-wide runs. See CLAUDE.md.
      - run: dotnet test Shokunin.sln --no-build --configuration Release -maxcpucount:1

  codegen-drift:
    runs-on: ubuntu-latest
    services:
      # The spec dump boots the real host, and Program.cs cannot start without a database. See
      # tools/codegen/dump-spec.ts for why this is preferred over an export-and-exit code path.
      postgres:
        image: postgres:16-alpine
        env:
          POSTGRES_DB: shokunin
          POSTGRES_USER: postgres
          POSTGRES_PASSWORD: postgres
        ports:
          - 5432:5432
        options: >-
          --health-cmd pg_isready
          --health-interval 10s
          --health-timeout 5s
          --health-retries 5
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.0.x'
      - uses: oven-sh/setup-bun@v2
      - run: bun install --frozen-lockfile
      - run: bun run codegen
      # Regenerate from the running app and fail on any difference, so the wire contract cannot
      # drift from the API without the merge going red.
      - run: git diff --exit-code tools/codegen/openapi.json clients/typescript

  commit-lint:
    if: github.event_name == 'pull_request'
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          fetch-depth: 0
      - uses: oven-sh/setup-bun@v2
      - run: bun install --frozen-lockfile
      - run: bunx commitlint --from ${{ github.event.pull_request.base.sha }} --to ${{ github.sha }}
```

- [ ] **Step 3: Verify the connection string matches**

The `codegen-drift` job relies on `service/src/Shokunin.Host/appsettings.Development.json`, which points at `Host=localhost;Port=5432;Database=shokunin;Username=postgres;Password=postgres`. Confirm the service container's `POSTGRES_DB`, `POSTGRES_USER`, and `POSTGRES_PASSWORD` match those values exactly. If they diverge, the job fails with a connection error rather than a drift report, which is a confusing failure to debug.

- [ ] **Step 4: Commit and push**

```bash
git add commitlint.config.js .github
git commit -m "ci: build, test, codegen drift, and commit lint on every push"
git push
```

- [ ] **Step 5: Watch the first run**

Open the pull request (or push to the existing branch) and watch all three jobs. This is the only verification available — the workflow's correctness cannot be asserted from a local run.

Expected: three green jobs. If `codegen-drift` reports a diff, the committed client was generated against a different spec than CI produces; regenerate locally with a clean `docker compose down -v && docker compose up -d` and recommit.

---

### Task 10: ADR-0027, the skills, and the READMEs

**Files:**
- Create: `docs/adr/0027-request-pipeline.md`
- Create: `service/README.md`
- Create: `service/src/Shokunin.Web/README.md`
- Create: `tools/README.md`
- Create: `.claude/skills/README.md`
- Rewrite: `.claude/skills/create-endpoint/SKILL.md`
- Rewrite: `.claude/skills/create-domain-service/SKILL.md`
- Rewrite: `.claude/skills/create-infrastructure/SKILL.md`
- Modify: `CLAUDE.md`
- Modify: `ROADMAP.md`

**Interfaces:**
- Consumes: everything built in Tasks 1–9.
- Produces: no code.

Note the three skill files are currently **untracked** — byte-identical copies of dotnet-jig's, never committed to this repository. This task is the first time they enter version control, and they must describe Shokunin before they do.

- [ ] **Step 1: Write ADR-0027**

Create `docs/adr/0027-request-pipeline.md` following the format of the existing ADRs in `docs/adr/` — read `docs/adr/0024-statechart-observability-activity-and-logs.md` first for the house style, particularly its `## Enforced by` section which names the specific test or mechanism behind each claim.

Sections: `# 27. The request pipeline contract`, `Status: accepted`, `## Context`, `## Decision`, `## Consequences`, `## Enforced by`.

The Decision records, each as its own paragraph: one endpoint is one class in a module's `Transport` folder with its request and response records beside it; `ResultEndpoint<TRequest, TResponse>` is the only place an `ErrorKind` becomes an HTTP status; every route carries its own `/v{n}/` segment and there is no global route prefix, so an endpoint can move to v2 alone; every response shape is ProblemDetails; wire types are distinct from domain types and a response is never `EntityInstance` and never a stringified `JObject`; the actor comes from `ICurrentUser` and never from a request body; shape validation is a colocated `Validator<TRequest>` while business rules are modeled failures.

The Decision must also record why FastEndpoints' own versioning was rejected — it produces a route suffix (`/instances/{id}/v1`) and defaults to an unversioned bare route, so it fails open on the exact mistake `SK0003` exists to catch.

The `## Enforced by` section must be honest about strength, not uniform. `SK0001` enforces the `ResultEndpoint` rule; `SK0003` enforces versioned routes; `SK0002` enforces the analyzer's own liveness — name the analyzer file and each rule id. The ProblemDetails rule is enforced by `FallbackExceptionHandler` plus `c.Errors.UseProblemDetails()` and by `ErrorContractTests` in `service/tests/Shokunin.IntegrationTests/`. The wire-versus-domain rule, the actor rule, and the validation-placement rule are enforced by **review only** — say so plainly, and say why an analyzer cannot draw the wire-versus-domain line without a hand-maintained type list that would rot.

Record two open edges: the dev actor header (`Security:AllowActorHeader`, `HeaderCurrentUser`) is a dated development affordance to be deleted when the authentication slice lands; and `service/tests/Shokunin.Modules.TestSupport` is outside the analyzer's reach because it lives under `service/tests/`, which was chosen over analyzer coverage so test-only endpoints stay one `ProjectReference` away from never reaching the deployed host.

- [ ] **Step 2: Rewrite create-endpoint**

Replace `.claude/skills/create-endpoint/SKILL.md` entirely:

```markdown
---
name: create-endpoint
description: Use when adding an HTTP endpoint to a module in the Shokunin service. Scaffolds a FastEndpoints endpoint in the module's Transport layer, deriving from ResultEndpoint so the Result envelope maps to an HTTP status in one place, on a versioned route, with an integration test.
---

# Create an endpoint

Read `docs/adr/0027-request-pipeline.md` first. Two of the rules below are compiler errors, not conventions.

## Steps

1. Confirm the target module and the service or store the endpoint calls. Modules live at `service/src/Shokunin.Modules.<Module>/`.
2. Create the endpoint in `service/src/Shokunin.Modules.<Module>/Transport/`, with its request and response records in the same file. Derive from `ResultEndpoint<TRequest, TResponse>`. Analyzer rule `SK0001` fails the build on an endpoint that derives straight from FastEndpoints' `Endpoint<,>`.
3. Declare the full versioned route: `Get("/v1/things/{id}")`. There is no global route prefix, deliberately, so that one endpoint can move to `/v2/` alone. Analyzer rule `SK0003` fails the build on a route without a `/v{n}/` segment, and on a route that is not a string literal.
4. Add `AllowAnonymous()`. `Policies(...)` does not apply yet — the service has no authentication. That is a later slice.
5. Never write a status code or an `if` for an expected failure in the handler. Return a `Result<T>` and let `SendResultAsync` map it: `Error.NotFound` becomes 404, `Error.Validation` 400, `Error.Conflict` 409.
6. Make the response a wire type, distinct from the domain or engine type. Never return `EntityInstance`, and never a `JObject` serialized to a string — a caller should not parse a field twice.
7. For shape validation, add a `Validator<TRequest>` beside the request. For a business rule, return a modeled `Error` from the service instead.
8. If the endpoint records who acted, read it from `ICurrentUser.Actor`. Never accept an actor from the request body.
9. Add an integration test in `service/tests/Shokunin.IntegrationTests/` driven through `SkeletonAppFactory`. Read that class's remarks first: configuration reaches the host through process environment variables set before `CreateClient()`, because `Program.cs` reads config eagerly before `Build()`, and only one factory may be live at a time.

## The shape it emits

The code sample below is indented here only because this plan cannot nest fenced blocks. In the SKILL.md file itself, wrap it in a ```csharp fence.

    public sealed class GetThingRequest
    {
        public string Id { get; set; } = "";
    }

    public sealed class ThingResponse
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    internal sealed class GetThingEndpoint(IThingStore things)
        : ResultEndpoint<GetThingRequest, ThingResponse>
    {
        public override void Configure()
        {
            Get("/v1/things/{id}");
            AllowAnonymous();
        }

        public override async Task HandleAsync(GetThingRequest req, CancellationToken ct)
        {
            var result = await things.Get(req.Id, ct);
            await SendResultAsync(result, t => t.ToResponse(), ct);
        }
    }

## Finally

Run `dotnet test Shokunin.sln -maxcpucount:1`. The `-maxcpucount:1` is required, not optional.

Then `docker compose up -d && bun run codegen`, and commit the regenerated `tools/codegen/openapi.json` and `clients/typescript/`. CI fails the pull request if the committed client has drifted from the API.
```

- [ ] **Step 3: Rewrite create-domain-service**

Replace `.claude/skills/create-domain-service/SKILL.md`. It must describe Shokunin's actual shape, not jig's. Read the current jig-copied file first so you know what is being replaced, then read `docs/adr/0021-persistence-provider-adapters-one-store.md` and `service/src/Shokunin.Modules.Workflows/Domain/ITriageDecisionStore.cs` as the worked example.

The content: a module owns a domain-shaped port in its `Domain/` folder, named for what the module does, never a generic `IRepository<T>`. The port lives in the module; the implementation lives in a per-provider adapter assembly (`Shokunin.Modules.<Module>.Persistence.Postgres`, `...Persistence.Mongo`) that is referenced and registered **explicitly at the composition root** in `service/src/Shokunin.Host/Program.cs`, never through an auto-discovered `IModule` — ADR-0021, and `Shokunin.Host.csproj` carries the long remark explaining that auto-discovery would wire two providers into one host. Every method takes a `CancellationToken` and threads it. Expected failures come back as `Result<T>` with a modeled `Error`, never as an exception; a duplicate is a `Conflict` via `IUniqueViolationClassifier`, not a 500. Every adapter is proven by one shared contract test run against all of them — point at `service/tests/Shokunin.IntegrationTests/TriageDecisionStoreContractTests.cs`.

- [ ] **Step 4: Rewrite create-infrastructure**

Replace `.claude/skills/create-infrastructure/SKILL.md`. Read `docs/adr/0026-di-primary-step-construction.md` and `NOTES.md` first.

The content: workflow steps are DI-constructed, registered as transients in the module's `IModule.Register`, and mapped by name in the `IStepTypeRegistry` dictionary — `service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs` is the worked example. There is a parameterless reflection fallback, and the loader fails fast at `Load()` when a type is neither DI-registered nor parameterless-constructible. Configuration binds through `AddOptions<T>().BindConfiguration("Section")`, read lazily unless the composition root genuinely needs it before `Build()`. Never fork workflow-core; if a capability cannot be reached through a public extension point, stop and surface it.

- [ ] **Step 5: Write the skills README**

Create `.claude/skills/README.md` recording what the three skills are for, that they were originally copied verbatim from dotnet-jig and pointed at that repository's ADR numbers and directory layout until this slice, and the standing obligation: when ADR-0027 changes, these change with it. State the honest limit — nothing enforces this, and a skill that drifts from the code teaches the wrong pattern with confidence.

- [ ] **Step 6: Write the component READMEs**

`service/README.md`: what the service is, how to run it (`docker compose up -d`, then `dotnet run --project service/src/Shokunin.Host`), the request flow from route through validator to `ResultEndpoint` to ProblemDetails, where endpoints live, the `/v1` versioning rule and why there is no global prefix, and pointers to ADR-0027 and `.claude/skills/create-endpoint`.

`service/src/Shokunin.Web/README.md`: the shared transport pieces — `ResultEndpoint` and its `ErrorKind`-to-status table, `FallbackExceptionHandler` and the rule that no internal detail crosses the boundary — and the rule that nothing module-specific belongs in this project.

`tools/README.md`: the analyzer rules `SK0001`, `SK0002`, `SK0003` with a sentence each on what they catch and why they are `NotConfigurable`; how to run the analyzer tests; the codegen pipeline and its Postgres prerequisite with the reason; and the warning that a non-deterministic generator would make the CI gate flake.

- [ ] **Step 7: Update CLAUDE.md**

Add to the "Read before you act" list a bullet for ADR-0027: read it before adding or changing an HTTP endpoint, and note that `SK0001` and `SK0003` are build errors rather than conventions.

Add to "Working here" a bullet: regenerating the client needs `docker compose up -d` first, and `bun run codegen` must be run and its output committed whenever an endpoint's shape changes, or CI's drift job fails the pull request.

- [ ] **Step 8: Rewrite ROADMAP.md**

`ROADMAP.md` currently states that the `Shokunin` service "does not exist yet" and that the distributed lock "belongs to the service, never the engine." Both were true before the statechart arc and neither is true now — the service exists under `service/`, and the lock landed in the engine under ADR-0025.

Rewrite the "Where v1 stands", "The library / service split", and "The service phase" sections to describe the current tree: the engine libraries under `engine/src/`, the statechart runtime and its ADRs 0015–0026, the service under `service/src/`, verified persistence on Mongo, Postgres, and in-memory, and this five-slice API surface arc with Slice 0 complete and slices 1–4 named. Keep the "Honest caveats" section's spirit and update its claims — persistence is no longer Mongo-and-in-memory only.

- [ ] **Step 9: Commit**

```bash
git add docs/adr .claude service/README.md service/src/Shokunin.Web/README.md tools/README.md CLAUDE.md ROADMAP.md
git commit -m "docs: ADR-0027 request pipeline contract, repo-correct skills, and component READMEs"
```

- [ ] **Step 10: Final verification**

```bash
dotnet test Shokunin.sln -maxcpucount:1
docker compose up -d && bun run codegen && git status --short
```

Expected: all tests pass, and codegen produces no diff.

Then push and confirm all three CI jobs are green before requesting review.

---

## Self-Review

**Spec coverage.** Every design section maps to a task: §1 versioned routes → Task 4 (with the FastEndpoints question resolved above the tasks); §2 OpenAPI and Scalar → Task 7; §3 one error contract → Task 5; §4 ambient caller → Task 6; §5 validation convention → Task 5 (the `EchoValidator` demonstrates it) and Task 10 (ADR-0027 records it); §6 analyzer → Tasks 1–3, wired in Task 4; §7 codegen → Task 8; §8 CI → Task 9; §9 skills → Task 10; ADR and READMEs → Task 10. The spec's implementation order is preserved, with its steps 1 and 2 becoming Tasks 1–4 so each analyzer rule gets its own review gate.

**One spec item was changed rather than implemented.** The spec placed test-only endpoints in the integration test assembly and exempted them from `SK0001`. That does not work with `ModuleDiscovery`'s assembly-name scan, so Task 5 creates `Shokunin.Modules.TestSupport` instead. The deviation and its reasoning are recorded above the File Structure section, and Task 10 requires ADR-0027 to record the resulting analyzer blind spot.

**Two spec items were added.** `ROADMAP.md` was listed in the spec as out of scope but "should not wait"; Task 10 does it, because Slice 0 is the last moment the roadmap can be corrected before four slices of new work make it worse. `CLAUDE.md` gains the ADR-0027 and codegen pointers, which the spec implied but did not list.

**Type consistency.** `ICurrentUser` exposes `Actor`, `IsAuthenticated`, `Scopes` in Task 6 and is consumed with exactly those names in Task 6 Step 6 and the Task 10 skill. `EchoResponse.Actor` is declared in Task 5 and populated in Task 6, which Task 5 Step 6 states explicitly. `EndpointContractAnalyzer`'s descriptors are named `MustDeriveFromResultEndpoint`, `AnalyzerNotWired`, `RouteMissingVersion` and referenced by those names in Tasks 2 and 3. `InspectType`'s signature changes in Task 2 and Task 3 shows the call site it gains. `SPEC_URL` in Task 8 matches the route registered in Task 7, and Task 7 Step 5 flags the dependency if it differs.
