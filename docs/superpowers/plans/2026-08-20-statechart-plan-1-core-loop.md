# Statechart Core Loop (Plan 1 of 4) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the domain-agnostic statechart core loop as a new library — a definition model, loader, JMESPath guards, `dataSchema` validation, an in-memory entity store and transition log, and a single-threaded runtime that drives the feature fixture through its whole lifecycle in a test.

**Architecture:** A new host-free library `Shokunin.Statecharts` consumes the engine (`Shokunin.Workflows`) for JMESPath binding only. The entity is a mutable row in an in-memory store (the source of truth, ADR-0018); each event is applied by a runtime that resolves a transition (first-match JMESPath guard, ADR-0017), writes the new state and status, validates `data` against the authored `dataSchema` (ADR-0020), and enters the target state. A state's activity is run through an `IActivityInvoker` seam — synchronous in this plan (a scripted fake), made durable via workflow-core in Plans 2 and 4. There is no workflow-core, no Mongo, and no concurrency here; those are later plans.

**Tech Stack:** .NET 10, Newtonsoft.Json (JObject data, ADR-0003), JmesPath.Net via the engine's `IPathBinder` (ADR-0005), NJsonSchema (MIT, already in the tree) for `dataSchema` validation, xUnit + FluentAssertions.

**Spec:** `docs/superpowers/specs/2026-08-20-statechart-bpm-runtime-design.md` (and the decisions it stands up, ADR-0015 through ADR-0020).

## Global Constraints

- **Target framework `net10.0`**; SDK is pinned by `global.json` to `10.0.102` (the machine default has a `dotnet sln add` bug — run `dotnet` from the repo root so the pin applies).
- **Central package management**: never put `Version=` on a `<PackageReference>`. Versions live in `Directory.Packages.props`; consuming csprojs reference versionlessly. All packages this plan needs are already versioned there (`NJsonSchema` 11.6.1, `JmesPath.Net` 1.0.304, `Newtonsoft.Json` 13.0.3, `xunit` 2.7.0, `FluentAssertions` 6.12.0).
- **US English only** in code, comments, and docs. No `Newtonsoft.Json.Schema` (request-limited license, ADR-0020) — use `NJsonSchema`.
- **Test invocation**: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj -maxcpucount:1` for this project; the full-solution gate is `dotnet test Shokunin.sln -maxcpucount:1` (the flag is mandatory — it serializes the test projects; see CLAUDE.md).
- **Behavior tests only** — assert observable state (returned values, store contents, the transition log), never internal counters (the engine's standing discipline).
- **Mocking library is FakeItEasy** when mocking is genuinely needed. Plan 1's tests need none — `ScriptedActivities` and `InMemoryEntityStore` are hand doubles by design (a scripted, stateful fake and a real in-process store, both clearer than a mock). When a later need arises, use FakeItEasy for *stubbing* (canned returns); use interaction verification (`MustHaveHappened`) only where the call itself is the observable behavior, never as a stand-in for asserting resulting state (that would violate the behavior-not-counters rule above). FakeItEasy is not yet in `Directory.Packages.props` — the first task that needs it adds the `<PackageVersion Include="FakeItEasy" Version="..." />` line there and a versionless reference in the test csproj.
- **Commits** follow the repo convention (Conventional Commits subject; the repo's commit trailer as configured). `main` is protection-locked — land via PR.
- This library stays **host-free and domain-agnostic**: nothing named `feature`, `policy`, or `kata` may appear in `Shokunin.Statecharts` production code. Domain names appear only in test fixtures.

---

### Task 1: Scaffold the `Shokunin.Statecharts` library and test project

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Shokunin.Statecharts.csproj`
- Create: `engine/src/Shokunin.Statecharts/Placeholder.cs`
- Create: `engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj`
- Create: `engine/tests/Shokunin.Statecharts.Tests/ScaffoldTests.cs`
- Modify: `Shokunin.sln` (add both projects)

**Interfaces:**
- Produces: the two projects every later task builds in; namespace roots `Shokunin.Statecharts` and `Shokunin.Statecharts.Tests`.

- [ ] **Step 1: Write the library csproj** (mirror `engine/src/Shokunin.Workflows/Shokunin.Workflows.csproj` — versionless refs)

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <PackageReference Include="JmesPath.Net" />
    <PackageReference Include="NJsonSchema" />
    <PackageReference Include="NJsonSchema.NewtonsoftJson" />
    <PackageReference Include="Newtonsoft.Json" />
    <PackageReference Include="Microsoft.Extensions.DependencyInjection.Abstractions" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="..\..\src\Shokunin.Workflows\Shokunin.Workflows.csproj" />
  </ItemGroup>
</Project>
```

- [ ] **Step 2: Add a placeholder type so the assembly builds**

```csharp
namespace Shokunin.Statecharts;

// Replaced as real types land; keeps the assembly non-empty for Task 1.
internal static class AssemblyMarker;
```

- [ ] **Step 3: Write the test csproj** (mirror `engine/tests/Shokunin.Workflows.Tests` but with NO Mongo packages and NO `xunit.runner.json` — this project is pure unit, no `mongod` contention)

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
    <PackageReference Include="Newtonsoft.Json" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="..\..\src\Shokunin.Statecharts\Shokunin.Statecharts.csproj" />
  </ItemGroup>
</Project>
```

- [ ] **Step 4: Write a trivial passing test**

```csharp
using FluentAssertions;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class ScaffoldTests
{
    [Fact]
    public void Statecharts_assembly_is_referenced_and_builds()
    {
        typeof(Shokunin.Statecharts.AssemblyMarker).Assembly
            .GetName().Name.Should().Be("Shokunin.Statecharts");
    }
}
```

(If `AssemblyMarker` is `internal`, add `[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Shokunin.Statecharts.Tests")]` in a new `engine/src/Shokunin.Statecharts/InternalsVisibleTo.cs`, mirroring the engine's `InternalsVisibleTo.cs`.)

- [ ] **Step 5: Add both projects to the solution**

Run from the repo root (so `global.json`'s pinned SDK applies):
```bash
dotnet sln Shokunin.sln add engine/src/Shokunin.Statecharts/Shokunin.Statecharts.csproj
dotnet sln Shokunin.sln add engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj
```

- [ ] **Step 6: Build and run the test**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj -maxcpucount:1`
Expected: PASS (1 test).

- [ ] **Step 7: Commit**

```bash
git add engine/src/Shokunin.Statecharts engine/tests/Shokunin.Statecharts.Tests Shokunin.sln
git commit -m "feat(statecharts): scaffold domain-agnostic statechart library + test project"
```

---

### Task 2: Definition DTOs and deserialization

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Definition/StatechartDefinition.cs`
- Create: `engine/src/Shokunin.Statecharts/Definition/StateDefinition.cs`
- Create: `engine/src/Shokunin.Statecharts/Definition/TransitionDefinition.cs`
- Test: `engine/tests/Shokunin.Statecharts.Tests/DefinitionDeserializationTests.cs`

**Interfaces:**
- Produces: `StatechartDefinition { string EntityType; int Version; JObject? DataSchema; string Initial; IReadOnlyDictionary<string, StateDefinition> States }`; `StateDefinition { string? Activity; IReadOnlyDictionary<string, IReadOnlyList<TransitionDefinition>> On; bool Terminal }`; `TransitionDefinition { string? When; string To }`. (No `deadline` yet — it arrives with its behavior in Plan 2.)

- [ ] **Step 1: Write the failing test**

```csharp
using FluentAssertions;
using Newtonsoft.Json;
using Shokunin.Statecharts.Definition;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class DefinitionDeserializationTests
{
    private const string Json = """
    {
      "entityType": "sample",
      "version": 1,
      "dataSchema": { "type": "object", "properties": { "risk": { "type": "string" } } },
      "initial": "a",
      "states": {
        "a": { "activity": "a-wf", "on": { "go": [ { "when": "data.risk == 'high'", "to": "b" }, { "to": "c" } ] } },
        "b": { "terminal": true },
        "c": { }
      }
    }
    """;

    [Fact]
    public void Deserializes_states_transitions_guards_and_dataSchema()
    {
        var def = JsonConvert.DeserializeObject<StatechartDefinition>(Json)!;

        def.EntityType.Should().Be("sample");
        def.Initial.Should().Be("a");
        def.DataSchema!["type"]!.Value<string>().Should().Be("object");
        def.States.Should().ContainKeys("a", "b", "c");
        def.States["a"].Activity.Should().Be("a-wf");
        def.States["a"].On["go"].Should().HaveCount(2);
        def.States["a"].On["go"][0].When.Should().Be("data.risk == 'high'");
        def.States["a"].On["go"][0].To.Should().Be("b");
        def.States["a"].On["go"][1].When.Should().BeNull();   // default
        def.States["b"].Terminal.Should().BeTrue();
        def.States["c"].Terminal.Should().BeFalse();
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj -maxcpucount:1`
Expected: FAIL (types do not exist / do not compile).

- [ ] **Step 3: Write the DTOs**

`TransitionDefinition.cs`:
```csharp
using Newtonsoft.Json;

namespace Shokunin.Statecharts.Definition;

public sealed class TransitionDefinition
{
    [JsonProperty("when")] public string? When { get; set; }
    [JsonProperty("to", Required = Required.Always)] public string To { get; set; } = default!;
}
```

`StateDefinition.cs`:
```csharp
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Shokunin.Statecharts.Definition;

public sealed class StateDefinition
{
    [JsonProperty("activity")] public string? Activity { get; set; }
    [JsonProperty("on")] public IReadOnlyDictionary<string, IReadOnlyList<TransitionDefinition>> On { get; set; }
        = new Dictionary<string, IReadOnlyList<TransitionDefinition>>();
    [JsonProperty("terminal")] public bool Terminal { get; set; }
}
```

`StatechartDefinition.cs`:
```csharp
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Shokunin.Statecharts.Definition;

public sealed class StatechartDefinition
{
    [JsonProperty("entityType", Required = Required.Always)] public string EntityType { get; set; } = default!;
    [JsonProperty("version", Required = Required.Always)] public int Version { get; set; }
    [JsonProperty("dataSchema")] public JObject? DataSchema { get; set; }
    [JsonProperty("initial", Required = Required.Always)] public string Initial { get; set; } = default!;
    [JsonProperty("states", Required = Required.Always)] public IReadOnlyDictionary<string, StateDefinition> States { get; set; }
        = new Dictionary<string, StateDefinition>();
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj -maxcpucount:1`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Definition engine/tests/Shokunin.Statecharts.Tests/DefinitionDeserializationTests.cs
git commit -m "feat(statecharts): definition DTOs (statechart, state, transition) + deserialization"
```

---

### Task 3: `StatechartLoader` with structural validation (fail-fast)

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Definition/StatechartLoadException.cs`
- Create: `engine/src/Shokunin.Statecharts/Definition/StatechartLoader.cs`
- Test: `engine/tests/Shokunin.Statecharts.Tests/StatechartLoaderTests.cs`

**Interfaces:**
- Consumes: `StatechartDefinition` (Task 2).
- Produces: `StatechartLoader.Load(string json) -> StatechartDefinition` (validated); throws `StatechartLoadException` on any structural violation. Mirrors `ShokuninDefinitionLoader.Load`'s fail-fast contract.

- [ ] **Step 1: Write the failing tests**

```csharp
using FluentAssertions;
using Shokunin.Statecharts.Definition;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class StatechartLoaderTests
{
    private static string Wrap(string states, string initial = "a") => $$"""
    { "entityType": "sample", "version": 1, "initial": "{{initial}}", "states": {{states}} }
    """;

    [Fact]
    public void Loads_a_valid_definition()
    {
        var def = new StatechartLoader().Load(Wrap("""{ "a": { "on": { "go": [ { "to": "b" } ] } }, "b": { "terminal": true } }"""));
        def.States.Should().ContainKeys("a", "b");
    }

    [Fact]
    public void Rejects_initial_that_is_not_a_state()
    {
        var act = () => new StatechartLoader().Load(Wrap("""{ "a": { "terminal": true } }""", initial: "missing"));
        act.Should().Throw<StatechartLoadException>().WithMessage("*initial*missing*");
    }

    [Fact]
    public void Rejects_transition_target_that_is_not_a_state()
    {
        var act = () => new StatechartLoader().Load(Wrap("""{ "a": { "on": { "go": [ { "to": "nowhere" } ] } } }"""));
        act.Should().Throw<StatechartLoadException>().WithMessage("*nowhere*");
    }

    [Fact]
    public void Rejects_blank_entityType()
    {
        var act = () => new StatechartLoader().Load("""{ "entityType": "  ", "version": 1, "initial": "a", "states": { "a": { "terminal": true } } }""");
        act.Should().Throw<StatechartLoadException>().WithMessage("*entityType*");
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter StatechartLoaderTests -maxcpucount:1`
Expected: FAIL (loader/exception do not exist).

- [ ] **Step 3: Write the exception and loader**

`StatechartLoadException.cs`:
```csharp
using System;

namespace Shokunin.Statecharts.Definition;

public sealed class StatechartLoadException(string message) : Exception(message);
```

`StatechartLoader.cs`:
```csharp
using System.Linq;
using Newtonsoft.Json;

namespace Shokunin.Statecharts.Definition;

public sealed class StatechartLoader
{
    public StatechartDefinition Load(string json)
    {
        StatechartDefinition def;
        try { def = JsonConvert.DeserializeObject<StatechartDefinition>(json)
            ?? throw new StatechartLoadException("Definition JSON deserialized to null."); }
        catch (JsonException ex) { throw new StatechartLoadException($"Definition JSON is invalid: {ex.Message}"); }

        if (string.IsNullOrWhiteSpace(def.EntityType))
            throw new StatechartLoadException("Definition 'entityType' must be a non-empty string.");
        if (def.States.Count == 0)
            throw new StatechartLoadException("Definition must declare at least one state.");
        if (!def.States.ContainsKey(def.Initial))
            throw new StatechartLoadException($"Definition 'initial' state '{def.Initial}' is not a declared state.");

        foreach (var (stateName, state) in def.States)
        foreach (var (evt, transitions) in state.On)
        foreach (var t in transitions)
        {
            if (string.IsNullOrWhiteSpace(t.To))
                throw new StatechartLoadException($"State '{stateName}' event '{evt}' has a transition with no 'to'.");
            if (!def.States.ContainsKey(t.To))
                throw new StatechartLoadException($"State '{stateName}' event '{evt}' targets '{t.To}', which is not a declared state.");
        }

        return def;
    }
}
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter StatechartLoaderTests -maxcpucount:1`
Expected: PASS (4 tests).

- [ ] **Step 5: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Definition/StatechartLoader.cs engine/src/Shokunin.Statecharts/Definition/StatechartLoadException.cs engine/tests/Shokunin.Statecharts.Tests/StatechartLoaderTests.cs
git commit -m "feat(statecharts): loader with fail-fast structural validation"
```

---

### Task 4: `dataSchema` load-time checks — valid schema + best-effort guard-path existence

**Files:**
- Modify: `engine/src/Shokunin.Statecharts/Definition/StatechartLoader.cs`
- Create: `engine/src/Shokunin.Statecharts/Definition/GuardPathScanner.cs`
- Test: `engine/tests/Shokunin.Statecharts.Tests/StatechartLoaderSchemaTests.cs`

**Interfaces:**
- Consumes: `StatechartDefinition.DataSchema` (Task 2), the loader (Task 3).
- Produces: `GuardPathScanner.ReferencedDataFields(string whenExpression) -> IReadOnlyCollection<string>` (best-effort: matches `data.<field>` tokens only). The loader now also rejects an invalid `dataSchema` and any guard that references a `data.<field>` absent from `dataSchema.properties` when a `dataSchema` is present.

> **Known limitation (state it in a code comment):** field extraction is best-effort — it recognizes simple `data.<identifier>` references only; complex JMESPath (filters, functions, pipes) is not statically decomposed here. Validate-on-write (Task 7) is the backstop. This matches the honesty note in the spec.

- [ ] **Step 1: Write the failing tests**

```csharp
using FluentAssertions;
using Shokunin.Statecharts.Definition;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class StatechartLoaderSchemaTests
{
    private static string With(string dataSchema, string when) => $$"""
    {
      "entityType": "sample", "version": 1, "initial": "a",
      "dataSchema": {{dataSchema}},
      "states": { "a": { "on": { "go": [ { "when": "{{when}}", "to": "b" } ] } }, "b": { "terminal": true } }
    }
    """;

    [Fact]
    public void Rejects_a_dataSchema_that_is_not_valid_json_schema()
    {
        var act = () => new StatechartLoader().Load(With(""" { "type": 123 } """, "data.risk == 'x'"));
        act.Should().Throw<StatechartLoadException>().WithMessage("*dataSchema*");
    }

    [Fact]
    public void Rejects_a_guard_that_references_a_field_absent_from_dataSchema()
    {
        var schema = """ { "type": "object", "properties": { "risk": { "type": "string" } } } """;
        var act = () => new StatechartLoader().Load(With(schema, "data.riskLevl == 'high'"));  // typo
        act.Should().Throw<StatechartLoadException>().WithMessage("*riskLevl*");
    }

    [Fact]
    public void Accepts_a_guard_whose_fields_are_all_declared()
    {
        var schema = """ { "type": "object", "properties": { "risk": { "type": "string" } } } """;
        var def = new StatechartLoader().Load(With(schema, "data.risk == 'high'"));
        def.Should().NotBeNull();
    }

    [Fact]
    public void Scanner_extracts_simple_data_field_references()
    {
        GuardPathScanner.ReferencedDataFields("data.risk == 'high' && data.tier == 2")
            .Should().BeEquivalentTo("risk", "tier");
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter StatechartLoaderSchemaTests -maxcpucount:1`
Expected: FAIL.

- [ ] **Step 3: Write the scanner**

`GuardPathScanner.cs`:
```csharp
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Shokunin.Statecharts.Definition;

// Best-effort: recognizes simple `data.<identifier>` references only. Complex JMESPath
// (filters, functions, pipes) is not decomposed here; validate-on-write is the backstop.
public static partial class GuardPathScanner
{
    [GeneratedRegex(@"\bdata\.([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex DataField();

    public static IReadOnlyCollection<string> ReferencedDataFields(string? whenExpression)
    {
        if (string.IsNullOrWhiteSpace(whenExpression)) return [];
        return DataField().Matches(whenExpression).Select(m => m.Groups[1].Value).Distinct().ToArray();
    }
}
```

- [ ] **Step 4: Add schema validation to the loader** (append before `return def;`)

```csharp
using NJsonSchema;   // add to usings

// ... inside Load, after the transition-target loop:
if (def.DataSchema is not null)
{
    JsonSchema schema;
    try { schema = JsonSchema.FromJsonAsync(def.DataSchema.ToString()).GetAwaiter().GetResult(); }
    catch (System.Exception ex) { throw new StatechartLoadException($"Definition 'dataSchema' is not a valid JSON Schema: {ex.Message}"); }

    var declared = schema.ActualProperties.Keys;   // NJsonSchema: declared property names
    foreach (var (stateName, state) in def.States)
    foreach (var (evt, transitions) in state.On)
    foreach (var t in transitions)
    foreach (var field in GuardPathScanner.ReferencedDataFields(t.When))
        if (!declared.Contains(field))
            throw new StatechartLoadException(
                $"State '{stateName}' event '{evt}' guard references 'data.{field}', absent from dataSchema.properties.");
}
```

> Verify against NJsonSchema 11.6.1: the declared-property accessor is `schema.ActualProperties` (or `schema.Properties`). If the member name differs, read the `data.<field>` keys directly from the raw `def.DataSchema["properties"]` JObject instead — that is dependency-free and equivalent for this check.

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter StatechartLoaderSchemaTests -maxcpucount:1`
Expected: PASS (4 tests).

- [ ] **Step 6: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Definition
git add engine/tests/Shokunin.Statecharts.Tests/StatechartLoaderSchemaTests.cs
git commit -m "feat(statecharts): load-time dataSchema validation + best-effort guard-path check"
```

---

### Task 5: Runtime model and in-memory entity store

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Runtime/EntityStatus.cs`
- Create: `engine/src/Shokunin.Statecharts/Runtime/EntityInstance.cs`
- Create: `engine/src/Shokunin.Statecharts/Runtime/TransitionRecord.cs`
- Create: `engine/src/Shokunin.Statecharts/Runtime/StateEvent.cs`
- Create: `engine/src/Shokunin.Statecharts/Runtime/IEntityStore.cs`
- Create: `engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityStore.cs`
- Create: `engine/src/Shokunin.Statecharts/Runtime/ConcurrencyException.cs`
- Test: `engine/tests/Shokunin.Statecharts.Tests/InMemoryEntityStoreTests.cs`

**Interfaces:**
- Produces: `EntityStatus` (InProgress, WaitingOnHuman, Failed, TimedOut, Completed); `EntityInstance { string Id; string EntityType; string State; EntityStatus Status; JObject Data; long Seq; DateTimeOffset? ClosedAt }` (mutable class); `StateEvent(string Type, JObject? Payload = null, string? By = null)`; `TransitionRecord(string EntityId, long Seq, string From, string Event, string? Guard, string To, string? By, DateTimeOffset At)`; `IEntityStore { EntityInstance? Load(string id); void Create(EntityInstance e); void Save(EntityInstance e); void AppendLog(TransitionRecord r); IReadOnlyList<TransitionRecord> Log(string id) }`. `Save` enforces optimistic concurrency on `Seq` and throws `ConcurrencyException` on mismatch (the seam Plan 3's fenced lock hardens).

- [ ] **Step 1: Write the failing tests**

```csharp
using System;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class InMemoryEntityStoreTests
{
    private static EntityInstance New(string id) => new()
    {
        Id = id, EntityType = "sample", State = "a", Status = EntityStatus.InProgress, Data = new JObject(), Seq = 0
    };

    [Fact]
    public void Create_then_load_returns_the_entity()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));
        store.Load("e1")!.State.Should().Be("a");
    }

    [Fact]
    public void Save_with_matching_seq_persists_and_advances_seq()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));
        var e = store.Load("e1")!;
        e.State = "b"; store.Save(e);
        store.Load("e1")!.State.Should().Be("b");
        store.Load("e1")!.Seq.Should().Be(1);
    }

    [Fact]
    public void Save_with_stale_seq_throws()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));
        var stale = store.Load("e1")!;
        var fresh = store.Load("e1")!;
        fresh.State = "b"; store.Save(fresh);           // advances stored seq to 1
        stale.State = "c";
        var act = () => store.Save(stale);              // stale.Seq == 0
        act.Should().Throw<ConcurrencyException>();
    }

    [Fact]
    public void Log_returns_appended_records_in_order()
    {
        var store = new InMemoryEntityStore();
        store.AppendLog(new TransitionRecord("e1", 1, "a", "go", null, "b", null, DateTimeOffset.UnixEpoch));
        store.AppendLog(new TransitionRecord("e1", 2, "b", "next", null, "c", null, DateTimeOffset.UnixEpoch));
        store.Log("e1").Select(r => r.To).Should().ContainInOrder("b", "c");
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter InMemoryEntityStoreTests -maxcpucount:1`
Expected: FAIL.

- [ ] **Step 3: Write the runtime model types**

`EntityStatus.cs`:
```csharp
namespace Shokunin.Statecharts.Runtime;

public enum EntityStatus { InProgress, WaitingOnHuman, Failed, TimedOut, Completed }
```

`EntityInstance.cs`:
```csharp
using System;
using Newtonsoft.Json.Linq;

namespace Shokunin.Statecharts.Runtime;

public sealed class EntityInstance
{
    public required string Id { get; init; }
    public required string EntityType { get; init; }
    public required string State { get; set; }
    public EntityStatus Status { get; set; }
    public JObject Data { get; set; } = new();
    public long Seq { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}
```

`TransitionRecord.cs`:
```csharp
using System;

namespace Shokunin.Statecharts.Runtime;

public sealed record TransitionRecord(
    string EntityId, long Seq, string From, string Event, string? Guard, string To, string? By, DateTimeOffset At);
```

`StateEvent.cs`:
```csharp
using Newtonsoft.Json.Linq;

namespace Shokunin.Statecharts.Runtime;

public sealed record StateEvent(string Type, JObject? Payload = null, string? By = null);
```

`ConcurrencyException.cs`:
```csharp
using System;

namespace Shokunin.Statecharts.Runtime;

public sealed class ConcurrencyException(string message) : Exception(message);
```

- [ ] **Step 4: Write the interface and in-memory store**

`IEntityStore.cs`:
```csharp
using System.Collections.Generic;

namespace Shokunin.Statecharts.Runtime;

public interface IEntityStore
{
    EntityInstance? Load(string id);
    void Create(EntityInstance entity);
    void Save(EntityInstance entity);                 // requires entity.Seq == stored.Seq; advances to Seq+1
    void AppendLog(TransitionRecord record);
    IReadOnlyList<TransitionRecord> Log(string id);
}
```

`InMemoryEntityStore.cs`:
```csharp
using System.Collections.Generic;
using System.Linq;

namespace Shokunin.Statecharts.Runtime;

public sealed class InMemoryEntityStore : IEntityStore
{
    private readonly Dictionary<string, EntityInstance> _entities = new();
    private readonly List<TransitionRecord> _log = new();

    public EntityInstance? Load(string id) =>
        _entities.TryGetValue(id, out var e) ? Clone(e) : null;

    public void Create(EntityInstance entity)
    {
        if (_entities.ContainsKey(entity.Id))
            throw new ConcurrencyException($"Entity '{entity.Id}' already exists.");
        _entities[entity.Id] = Clone(entity);
    }

    public void Save(EntityInstance entity)
    {
        if (!_entities.TryGetValue(entity.Id, out var stored))
            throw new ConcurrencyException($"Entity '{entity.Id}' does not exist.");
        if (stored.Seq != entity.Seq)
            throw new ConcurrencyException($"Stale write to '{entity.Id}': expected seq {stored.Seq}, got {entity.Seq}.");
        entity.Seq += 1;
        _entities[entity.Id] = Clone(entity);
    }

    public void AppendLog(TransitionRecord record) => _log.Add(record);

    public IReadOnlyList<TransitionRecord> Log(string id) =>
        _log.Where(r => r.EntityId == id).ToList();

    // Clone so callers cannot mutate stored state without going through Save (models a real store).
    private static EntityInstance Clone(EntityInstance e) => new()
    {
        Id = e.Id, EntityType = e.EntityType, State = e.State, Status = e.Status,
        Data = (Newtonsoft.Json.Linq.JObject)e.Data.DeepClone(), Seq = e.Seq, ClosedAt = e.ClosedAt
    };
}
```

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter InMemoryEntityStoreTests -maxcpucount:1`
Expected: PASS (4 tests).

- [ ] **Step 6: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Runtime engine/tests/Shokunin.Statecharts.Tests/InMemoryEntityStoreTests.cs
git commit -m "feat(statecharts): runtime model + in-memory entity store with optimistic concurrency"
```

---

### Task 6: Guard evaluation and transition resolution (first-match-wins)

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Runtime/TransitionResolver.cs`
- Test: `engine/tests/Shokunin.Statecharts.Tests/TransitionResolverTests.cs`

**Interfaces:**
- Consumes: `IPathBinder` (from `Shokunin.Workflows.Binding`), `StateDefinition`/`TransitionDefinition` (Task 2).
- Produces: `TransitionResolver(IPathBinder binder)`; `TransitionResolver.Resolve(StateDefinition state, string eventType, JObject data) -> TransitionDefinition?` — the first transition for `eventType` whose `When` is null (default) or evaluates truthy; `null` if the event is not handled or no guard matches.

> **Verify accessibility first (Step 0 below):** confirm `Shokunin.Workflows.Binding.IPathBinder` and `BinderRegistry` are `public`. If either is `internal`, add `[assembly: InternalsVisibleTo("Shokunin.Statecharts")]` to `Shokunin.Workflows` (mirror its existing `InternalsVisibleTo.cs`). The loader constructor takes `IBinderRegistry`, so these are expected to be public.

- [ ] **Step 0: Confirm the binder types are reachable**

Run: `dotnet build engine/src/Shokunin.Statecharts/Shokunin.Statecharts.csproj` after adding a throwaway `using Shokunin.Workflows.Binding; var _ = new BinderRegistry().Resolve("jmespath");` in a scratch method. If it compiles, delete the scratch and proceed. If not, add the `InternalsVisibleTo` entry to the engine.

- [ ] **Step 1: Write the failing tests**

```csharp
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class TransitionResolverTests
{
    private static TransitionResolver Resolver() => new(new BinderRegistry().Resolve("jmespath"));

    private static StateDefinition State() => new()
    {
        On = new Dictionary<string, IReadOnlyList<TransitionDefinition>>
        {
            ["build.succeeded"] = new[]
            {
                new TransitionDefinition { When = "data.riskLevel == 'high'", To = "test" },
                new TransitionDefinition { To = "deploy" }   // default
            }
        }
    };

    [Fact]
    public void First_matching_guard_wins()
    {
        var data = new JObject { ["riskLevel"] = "high" };
        Resolver().Resolve(State(), "build.succeeded", data)!.To.Should().Be("test");
    }

    [Fact]
    public void Falls_through_to_the_unconditional_default()
    {
        var data = new JObject { ["riskLevel"] = "low" };
        Resolver().Resolve(State(), "build.succeeded", data)!.To.Should().Be("deploy");
    }

    [Fact]
    public void Unhandled_event_resolves_to_null()
    {
        Resolver().Resolve(State(), "unknown.event", new JObject()).Should().BeNull();
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter TransitionResolverTests -maxcpucount:1`
Expected: FAIL.

- [ ] **Step 3: Write the resolver**

```csharp
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Binding;

namespace Shokunin.Statecharts.Runtime;

public sealed class TransitionResolver(IPathBinder binder)
{
    public TransitionDefinition? Resolve(StateDefinition state, string eventType, JObject data)
    {
        if (!state.On.TryGetValue(eventType, out var transitions)) return null;
        foreach (var t in transitions)
            if (t.When is null || IsTruthy(binder.Select(data, t.When)))
                return t;
        return null;
    }

    private static bool IsTruthy(JToken? token) =>
        token is { Type: JTokenType.Boolean } && token.Value<bool>();
}
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter TransitionResolverTests -maxcpucount:1`
Expected: PASS (3 tests).

- [ ] **Step 5: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Runtime/TransitionResolver.cs engine/tests/Shokunin.Statecharts.Tests/TransitionResolverTests.cs
git commit -m "feat(statecharts): JMESPath guard evaluation + first-match transition resolution"
```

---

### Task 7: `DataSchemaValidator` — validate-on-write (open)

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Runtime/DataSchemaValidator.cs`
- Create: `engine/src/Shokunin.Statecharts/Runtime/DataValidationException.cs`
- Test: `engine/tests/Shokunin.Statecharts.Tests/DataSchemaValidatorTests.cs`

**Interfaces:**
- Produces: `DataSchemaValidator(JObject? dataSchema)`; `DataSchemaValidator.Validate(JObject data)` — throws `DataValidationException` if a declared field's type is violated; a `null` schema is a no-op; undeclared fields pass (open, ADR-0020).

- [ ] **Step 1: Write the failing tests**

```csharp
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class DataSchemaValidatorTests
{
    private static JObject Schema() => JObject.Parse(
        """ { "type": "object", "properties": { "riskLevel": { "enum": ["high","medium","low"] } }, "required": ["riskLevel"] } """);

    [Fact]
    public void Accepts_data_matching_declared_fields()
    {
        var v = new DataSchemaValidator(Schema());
        var act = () => v.Validate(new JObject { ["riskLevel"] = "high" });
        act.Should().NotThrow();
    }

    [Fact]
    public void Allows_additional_undeclared_fields_open()
    {
        var v = new DataSchemaValidator(Schema());
        var act = () => v.Validate(new JObject { ["riskLevel"] = "high", ["extra"] = 42 });
        act.Should().NotThrow();
    }

    [Fact]
    public void Rejects_a_declared_field_with_the_wrong_value()
    {
        var v = new DataSchemaValidator(Schema());
        var act = () => v.Validate(new JObject { ["riskLevel"] = "critical" });   // not in enum
        act.Should().Throw<DataValidationException>();
    }

    [Fact]
    public void Null_schema_is_a_no_op()
    {
        var act = () => new DataSchemaValidator(null).Validate(new JObject { ["anything"] = true });
        act.Should().NotThrow();
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter DataSchemaValidatorTests -maxcpucount:1`
Expected: FAIL.

- [ ] **Step 3: Write the validator**

```csharp
using System.Linq;
using Newtonsoft.Json.Linq;
using NJsonSchema;

namespace Shokunin.Statecharts.Runtime;

public sealed class DataSchemaValidator
{
    private readonly JsonSchema? _schema;

    public DataSchemaValidator(JObject? dataSchema) =>
        _schema = dataSchema is null ? null : JsonSchema.FromJsonAsync(dataSchema.ToString()).GetAwaiter().GetResult();

    public void Validate(JObject data)
    {
        if (_schema is null) return;
        var errors = _schema.Validate(data);   // NJsonSchema: ICollection<ValidationError>; open unless additionalProperties:false
        if (errors.Count > 0)
            throw new DataValidationException(
                "Entity data violates dataSchema: " + string.Join("; ", errors.Select(e => $"{e.Path} {e.Kind}")));
    }
}
```

`DataValidationException.cs`:
```csharp
using System;

namespace Shokunin.Statecharts.Runtime;

public sealed class DataValidationException(string message) : Exception(message);
```

> Verify against NJsonSchema 11.6.1: `JsonSchema.Validate(JToken)` returns `ICollection<ValidationError>` with `.Path` and `.Kind`. If the `JToken` overload is absent, pass `data.ToString()` to the `string` overload.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter DataSchemaValidatorTests -maxcpucount:1`
Expected: PASS (4 tests).

- [ ] **Step 5: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Runtime/DataSchemaValidator.cs engine/src/Shokunin.Statecharts/Runtime/DataValidationException.cs engine/tests/Shokunin.Statecharts.Tests/DataSchemaValidatorTests.cs
git commit -m "feat(statecharts): validate-on-write of entity data against dataSchema (open)"
```

---

### Task 8: `StatechartRuntime` — the single-threaded core loop

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Runtime/IActivityInvoker.cs`
- Create: `engine/src/Shokunin.Statecharts/Runtime/StatechartRuntime.cs`
- Test: `engine/tests/Shokunin.Statecharts.Tests/StatechartRuntimeTests.cs`

**Interfaces:**
- Consumes: `StatechartDefinition` (Task 2), `IEntityStore` (Task 5), `TransitionResolver` (Task 6), `DataSchemaValidator` (Task 7), `IPathBinder` (engine).
- Produces: `IActivityInvoker { IReadOnlyList<StateEvent> Invoke(string activityId, EntityInstance entity) }`; `StatechartRuntime(StatechartDefinition def, IEntityStore store, IPathBinder binder, IActivityInvoker activities, Func<DateTimeOffset> clock)`; `Create(string id, JObject initialData) -> EntityInstance`; `Dispatch(string entityId, StateEvent evt)`. `Dispatch` processes an internal work-queue: for each event it merges the payload into `data`, validates, resolves the transition, writes `{state, status}` and appends a `TransitionRecord` through `store.Save`/`AppendLog`, then enters the target — launching its activity (enqueue its emitted events), marking a terminal state `Completed`, or a state with no activity `WaitingOnHuman`.

> **Injected clock:** `Date.Now`/`DateTimeOffset.Now` are banned in this codebase's deterministic paths — take a `Func<DateTimeOffset> clock` and use it for `TransitionRecord.At` and `ClosedAt`. Tests pass a fixed clock.

- [ ] **Step 1: Write the failing tests** (a scripted fake invoker drives automated chains; absence of an activity models a human wait)

```csharp
using System;
using System.Collections.Generic;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class StatechartRuntimeTests
{
    // a -> (auto activity emits go) -> b(terminal)
    private const string Auto = """
    {
      "entityType": "sample", "version": 1, "initial": "a",
      "states": {
        "a": { "activity": "a-wf", "on": { "go": [ { "to": "b" } ] } },
        "b": { "terminal": true }
      }
    }
    """;

    private sealed class FakeInvoker(Func<string, IReadOnlyList<StateEvent>> script) : IActivityInvoker
    {
        public IReadOnlyList<StateEvent> Invoke(string activityId, EntityInstance entity) => script(activityId);
    }

    private static StatechartRuntime Runtime(string json, IActivityInvoker inv)
    {
        var def = new StatechartLoader().Load(json);
        return new StatechartRuntime(def, new InMemoryEntityStore(), new BinderRegistry().Resolve("jmespath"),
            inv, () => DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public void Automated_activity_drives_to_terminal_and_marks_completed()
    {
        var store = new InMemoryEntityStore();
        var def = new StatechartLoader().Load(Auto);
        var rt = new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new FakeInvoker(_ => new[] { new StateEvent("go") }), () => DateTimeOffset.UnixEpoch);

        var e = rt.Create("e1", new JObject());

        store.Load("e1")!.State.Should().Be("b");
        store.Load("e1")!.Status.Should().Be(EntityStatus.Completed);
    }

    [Fact]
    public void State_without_an_activity_waits_on_a_human_then_resumes_on_the_event()
    {
        const string json = """
        {
          "entityType": "sample", "version": 1, "initial": "wait",
          "states": {
            "wait": { "on": { "approved": [ { "to": "done" } ] } },
            "done": { "terminal": true }
          }
        }
        """;
        var store = new InMemoryEntityStore();
        var def = new StatechartLoader().Load(json);
        var rt = new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new FakeInvoker(_ => Array.Empty<StateEvent>()), () => DateTimeOffset.UnixEpoch);

        rt.Create("e1", new JObject());
        store.Load("e1")!.Status.Should().Be(EntityStatus.WaitingOnHuman);

        rt.Dispatch("e1", new StateEvent("approved", by: "user:jane"));
        store.Load("e1")!.State.Should().Be("done");
        store.Load("e1")!.Status.Should().Be(EntityStatus.Completed);
        store.Log("e1")[^1].By.Should().Be("user:jane");
    }

    [Fact]
    public void Event_payload_merges_into_data_before_the_guard_reads_it()
    {
        const string json = """
        {
          "entityType": "sample", "version": 1, "initial": "s",
          "dataSchema": { "type": "object", "properties": { "risk": { "type": "string" } } },
          "states": {
            "s": { "on": { "decided": [ { "when": "data.risk == 'high'", "to": "hi" }, { "to": "lo" } ] } },
            "hi": { "terminal": true }, "lo": { "terminal": true }
          }
        }
        """;
        var store = new InMemoryEntityStore();
        var def = new StatechartLoader().Load(json);
        var rt = new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new FakeInvoker(_ => Array.Empty<StateEvent>()), () => DateTimeOffset.UnixEpoch);

        rt.Create("e1", new JObject());
        rt.Dispatch("e1", new StateEvent("decided", new JObject { ["risk"] = "high" }));
        store.Load("e1")!.State.Should().Be("hi");
    }

    [Fact]
    public void Unhandled_event_in_current_state_is_a_no_op()
    {
        var store = new InMemoryEntityStore();
        var def = new StatechartLoader().Load(Auto);
        // activity emits nothing, so the entity rests in 'a' waiting
        var rt = new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new FakeInvoker(_ => Array.Empty<StateEvent>()), () => DateTimeOffset.UnixEpoch);
        rt.Create("e1", new JObject());
        var before = store.Load("e1")!;

        rt.Dispatch("e1", new StateEvent("nonsense"));
        var after = store.Load("e1")!;
        after.State.Should().Be(before.State);
        after.Seq.Should().Be(before.Seq);   // no write happened
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter StatechartRuntimeTests -maxcpucount:1`
Expected: FAIL.

- [ ] **Step 3: Write the activity seam**

`IActivityInvoker.cs`:
```csharp
using System.Collections.Generic;

namespace Shokunin.Statecharts.Runtime;

// Runs a state's activity and returns the outcome event(s) it emits. Synchronous in Plan 1
// (a scripted fake in tests); Plans 2 and 4 make this durable/async via workflow-core.
public interface IActivityInvoker
{
    IReadOnlyList<StateEvent> Invoke(string activityId, EntityInstance entity);
}
```

- [ ] **Step 4: Write the runtime**

`StatechartRuntime.cs`:
```csharp
using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Binding;

namespace Shokunin.Statecharts.Runtime;

public sealed class StatechartRuntime
{
    private readonly StatechartDefinition _def;
    private readonly IEntityStore _store;
    private readonly TransitionResolver _resolver;
    private readonly DataSchemaValidator _validator;
    private readonly IActivityInvoker _activities;
    private readonly Func<DateTimeOffset> _clock;

    public StatechartRuntime(StatechartDefinition def, IEntityStore store, IPathBinder binder,
        IActivityInvoker activities, Func<DateTimeOffset> clock)
    {
        _def = def;
        _store = store;
        _resolver = new TransitionResolver(binder);
        _validator = new DataSchemaValidator(def.DataSchema);
        _activities = activities;
        _clock = clock;
    }

    public EntityInstance Create(string id, JObject initialData)
    {
        _validator.Validate(initialData);
        var entity = new EntityInstance
        {
            Id = id, EntityType = _def.EntityType, State = _def.Initial,
            Status = EntityStatus.InProgress, Data = initialData, Seq = 0
        };
        _store.Create(entity);
        var queue = new Queue<StateEvent>();
        EnterState(entity, queue);      // enter the initial state
        Drain(id, queue);
        return _store.Load(id)!;
    }

    public void Dispatch(string entityId, StateEvent evt)
    {
        var queue = new Queue<StateEvent>();
        queue.Enqueue(evt);
        Drain(entityId, queue);
    }

    private void Drain(string entityId, Queue<StateEvent> queue)
    {
        while (queue.Count > 0)
        {
            var evt = queue.Dequeue();
            var entity = _store.Load(entityId) ?? throw new InvalidOperationException($"Entity '{entityId}' not found.");
            var state = _def.States[entity.State];

            var merged = (JObject)entity.Data.DeepClone();
            if (evt.Payload is not null) merged.Merge(evt.Payload, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });

            var transition = _resolver.Resolve(state, evt.Type, merged);
            if (transition is null) continue;   // unhandled event: drop (standard statechart behavior)

            _validator.Validate(merged);         // reject a malformed write before it persists

            var from = entity.State;
            entity.Data = merged;
            entity.State = transition.To;
            entity.Status = EntityStatus.InProgress;
            _store.Save(entity);
            _store.AppendLog(new TransitionRecord(entityId, entity.Seq, from, evt.Type, transition.When, transition.To, evt.By, _clock()));

            EnterState(entity, queue);
        }
    }

    private void EnterState(EntityInstance entity, Queue<StateEvent> queue)
    {
        var state = _def.States[entity.State];
        if (state.Terminal)
        {
            entity.Status = EntityStatus.Completed;
            entity.ClosedAt = _clock();
            _store.Save(entity);
            return;
        }
        if (state.Activity is null)
        {
            entity.Status = EntityStatus.WaitingOnHuman;
            _store.Save(entity);
            return;
        }
        entity.Status = EntityStatus.InProgress;
        _store.Save(entity);
        foreach (var emitted in _activities.Invoke(state.Activity, entity))
            queue.Enqueue(emitted);
    }
}
```

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter StatechartRuntimeTests -maxcpucount:1`
Expected: PASS (4 tests).

- [ ] **Step 6: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Runtime/StatechartRuntime.cs engine/src/Shokunin.Statecharts/Runtime/IActivityInvoker.cs engine/tests/Shokunin.Statecharts.Tests/StatechartRuntimeTests.cs
git commit -m "feat(statecharts): single-threaded core loop (create, dispatch, enter-state, activity seam)"
```

---

### Task 9: The feature fixture — full lifecycle end-to-end (the thesis proof)

**Files:**
- Create: `engine/tests/Shokunin.Statecharts.Tests/fixtures/feature.statechart.json`
- Test: `engine/tests/Shokunin.Statecharts.Tests/FeatureLifecycleTests.cs`
- Modify: `engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj` (copy the fixture to output)

**Interfaces:**
- Consumes: everything from Tasks 2-8. Produces no new production types — this task proves the runtime drives a real domain fixture with **no domain-specific code in the library** (the ADR-0015 thesis and the plan's kill switch).

- [ ] **Step 1: Write the fixture** (the feature lifecycle from the spec, WITHOUT `deadline` — deadlines arrive in Plan 2)

`fixtures/feature.statechart.json`:
```json
{
  "entityType": "feature",
  "version": 1,
  "dataSchema": {
    "type": "object",
    "properties": {
      "title":     { "type": "string" },
      "riskLevel": { "enum": ["high", "medium", "low"] }
    },
    "required": ["title", "riskLevel"]
  },
  "initial": "plan",
  "states": {
    "plan":   { "on": { "prd.approved": [ { "to": "build" } ] } },
    "build":  { "activity": "build-wf",
                "on": {
                  "build.succeeded": [ { "when": "data.riskLevel == 'high'", "to": "test" }, { "to": "deploy" } ],
                  "build.failed":    [ { "to": "build" } ]
                } },
    "test":   { "activity": "test-wf",
                "on": { "test.passed": [ { "to": "deploy" } ], "test.failed": [ { "to": "build" } ] } },
    "deploy": { "activity": "deploy-wf",
                "on": { "deploy.succeeded": [ { "to": "done" } ] } },
    "done":   { "terminal": true }
  }
}
```

- [ ] **Step 2: Copy the fixture to the test output** (add to the test csproj `<ItemGroup>`)

```xml
<ItemGroup>
  <None Update="fixtures/feature.statechart.json"><CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory></None>
</ItemGroup>
```

- [ ] **Step 3: Write the failing end-to-end test** (a scripted invoker plays out a `build.failed` loop, then a high-risk success routed through `test`)

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class FeatureLifecycleTests
{
    // Scripted activities: build fails once, then succeeds; test passes; deploy succeeds.
    private sealed class ScriptedActivities : IActivityInvoker
    {
        private int _builds;
        public IReadOnlyList<StateEvent> Invoke(string activityId, EntityInstance entity) => activityId switch
        {
            "build-wf"  => new[] { ++_builds == 1 ? new StateEvent("build.failed") : new StateEvent("build.succeeded") },
            "test-wf"   => new[] { new StateEvent("test.passed") },
            "deploy-wf" => new[] { new StateEvent("deploy.succeeded") },
            _ => Array.Empty<StateEvent>()
        };
    }

    [Fact]
    public void High_risk_feature_walks_plan_build_retry_test_deploy_done()
    {
        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var def = new StatechartLoader().Load(json);
        var store = new InMemoryEntityStore();
        var rt = new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new ScriptedActivities(), () => DateTimeOffset.UnixEpoch);

        // Create: sits in 'plan' (no activity) waiting on human PRD approval.
        rt.Create("f1", new JObject { ["title"] = "SSO login", ["riskLevel"] = "high" });
        store.Load("f1")!.State.Should().Be("plan");
        store.Load("f1")!.Status.Should().Be(EntityStatus.WaitingOnHuman);

        // Human approves the PRD -> build launches, fails once (loops), succeeds, high-risk routes to test,
        // test passes -> deploy -> deploy succeeds -> done. All driven by the scripted activities.
        rt.Dispatch("f1", new StateEvent("prd.approved", by: "user:pm"));

        var e = store.Load("f1")!;
        e.State.Should().Be("done");
        e.Status.Should().Be(EntityStatus.Completed);

        // The transition log is the audit trail: prove the retry loop and the guarded high->test hop happened.
        var hops = store.Log("f1").Select(r => $"{r.From}-{r.Event}->{r.To}").ToArray();
        hops.Should().ContainInOrder(
            "plan-prd.approved->build",
            "build-build.failed->build",
            "build-build.succeeded->test",
            "test-test.passed->deploy",
            "deploy-deploy.succeeded->done");
    }

    [Fact]
    public void Creating_with_data_that_violates_the_schema_is_rejected()
    {
        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var def = new StatechartLoader().Load(json);
        var rt = new StatechartRuntime(def, new InMemoryEntityStore(), new BinderRegistry().Resolve("jmespath"),
            new ScriptedActivities(), () => DateTimeOffset.UnixEpoch);

        var act = () => rt.Create("bad", new JObject { ["title"] = "x", ["riskLevel"] = "critical" }); // not in enum
        act.Should().Throw<DataValidationException>();
    }
}
```

- [ ] **Step 4: Run the tests to verify they pass**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj --filter FeatureLifecycleTests -maxcpucount:1`
Expected: PASS (2 tests).

- [ ] **Step 5: Run the whole new project, then the whole solution**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj -maxcpucount:1`
Expected: PASS (all).
Run: `dotnet test Shokunin.sln -maxcpucount:1`
Expected: PASS (nothing else regressed).

- [ ] **Step 6: Commit**

```bash
git add engine/tests/Shokunin.Statecharts.Tests/fixtures engine/tests/Shokunin.Statecharts.Tests/FeatureLifecycleTests.cs engine/tests/Shokunin.Statecharts.Tests/Shokunin.Statecharts.Tests.csproj
git commit -m "test(statecharts): feature lifecycle end-to-end proves the domain-agnostic core loop"
```

---

## What Plan 1 deliberately does NOT do (handed to Plans 2-4)

- **No workflow-core, no durability, no Mongo.** The transition is an in-process loop, not yet a durable workflow. Plan 2 hosts the same operations inside workflow-core steps against Mongo and adds restart-survival.
- **No `deadline` / escalation timer.** The `DeadlineDefinition` and the epoch-gated timer (ADR-0019) arrive in Plan 2 with their race test.
- **No concurrency / lock.** `Save`'s optimistic `Seq` check is the seam; Plan 3 builds the fenced, renewing per-entity lock (ADR-0018) and proves concurrent-event serialization.
- **No real activities, no intake edge, no policy domain.** `IActivityInvoker` is a synchronous fake here; Plan 4 wires real agent/HITL activities (reusing the kata `waitFor` composition), the HTTP intake edge, and runs the policy acceptance test (a second domain, data only).

## Self-review notes (checked against the spec)

- **Spec coverage:** definition model + loader (Task 2-4), guards first-match (Task 6), `dataSchema` load + write validation (Task 4, 7), lean entity + status projection + transition log (Task 5, 8), the generic domain-agnostic loop (Task 8), the feature fixture (Task 9). Deferred spec items (durability, timer, lock, intake, policy) are explicitly booked above, not dropped.
- **Type consistency:** `StatechartRuntime.Create/Dispatch`, `IEntityStore.Load/Create/Save/AppendLog/Log`, `TransitionResolver.Resolve`, `DataSchemaValidator.Validate`, `IActivityInvoker.Invoke`, and the `EntityInstance`/`StateEvent`/`TransitionRecord` shapes are used identically across tasks.
- **Two verification points** are called out inline rather than assumed: NJsonSchema's `ActualProperties`/`Validate(JToken)` member names (Task 4, 7) and the visibility of `IPathBinder`/`BinderRegistry` across the assembly boundary (Task 6, Step 0). Both have a stated fallback.
