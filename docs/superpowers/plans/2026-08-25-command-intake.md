# Command Intake (Slice 3) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Open the HTTP door onto the statechart runtime — `POST /v1/entities/{id}/commands` records a client-identified command durably, dispatches it inline, and answers `202` with a `Location` of `/v1/commands/{commandId}`, which `GET /v1/commands/{id}` reads back.

**Architecture:** The endpoint writes a `pending` row, dispatches synchronously (the dispatcher already runs the transition to completion under the per-entity lock), and resolves the row to a terminal status. There is no background worker. Idempotency is a stored fingerprint; recovery of a `pending` row is client-driven and guarded by the entity's `seq`. The one engine change is making `IStatechartDispatcher.Dispatch` return the verdict it currently only writes to a trace span.

**Tech Stack:** .NET 10 (SDK pinned 10.0.102 by `global.json`), workflow-core 3.14.0 unmodified, EF Core 8.0.17 + Npgsql, MongoDB.Driver, FastEndpoints, Newtonsoft.Json, xUnit + FluentAssertions, Testcontainers (Postgres) and EphemeralMongo.

**Spec:** `docs/superpowers/specs/2026-08-25-command-intake-design.md` — read it before Task 1. The plan argues from it; where this plan and the spec disagree, the spec is wrong and must be corrected, not silently diverged from.

## Global Constraints

- **Never fork workflow-core.** Every customization goes through public extension points. This is the repo's one hard rule.
- **Build and test with `-maxcpucount:1`, always**, including any command a subagent scripts: `dotnet test Shokunin.sln -maxcpucount:1`. Without it, the solution's 13 test projects launch parallel vstest invocations and the Mongo-backed suites contend. This is load-bearing, not a preference.
- **TDD.** Failing test first, watch it fail, minimal implementation, watch it pass, commit. No production code without a test driving it.
- **US English** in docs, commits, comments, identifiers, and user-facing strings.
- **Conventional Commits:** `type(scope): subject`.
- **Markdown is one line per paragraph.** Never hard-wrap to a column width. Enforced by the `.claude/hooks/check-hard-wraps.ts` PostToolUse hook, which fails the edit.
- **Voice:** commit messages, code comments, identifiers, docs, and user-facing strings stay sober. No character, no jokes.
- **Adding a table means adding a migration.** `dotnet ef migrations add <Name> --project <that assembly>`. A model edit without a migration produces nothing on any database that already exists, and nothing in CI catches it (EF Core 8 has no `has-pending-model-changes`).
- **A context's migrations live in that context's own provider assembly**, addressed by that context's own `MigrationsAssembly` / `MigrationsHistoryTable` / probe-table constants. Two contexts sharing one history table each read the other's rows as their own and skip real migrations.
- **The first `dotnet ef migrations add` against a brand-new project fails with `MSB4057: The target "GetEFProjectMetadata" does not exist`.** Pass `--msbuildprojectextensionspath artifacts/obj/<ProjectName>` on that first call. Subsequent calls against the same project do not need it.
- **A new completion poll uses `TestTimeouts.ToFinish(...)`** from `engine/tests/Shokunin.TestSupport`, never a second mechanism. A window asserting something did NOT happen must never be scaled.
- **Analyzer rules are build errors, not conventions:** `SK0001` (endpoints derive from `ResultEndpoint`), `SK0003` (versioned string-literal route), `SK0004` (intra-module layer map), `SK0007` (no store-assigned identity), `SK0008` (a module reaches another only through its `.Contracts` assembly).
- **Regenerating the TypeScript client needs a live Postgres first** (`docker compose up -d`), because `Program.cs` reads its connection string eagerly before `builder.Build()`.

---

## File Structure

**Engine (`engine/src/Shokunin.Statecharts/Durable/`)**
- `DispatchOutcome.cs` — new. The verdict enum, named against `StatechartDiagnostics.Outcomes`' frozen strings.
- `StateEventInput.cs` — modify. Gains an `Outcome` member on the existing instance-`JObject` channel.
- `ApplyTransitionStep.cs` — modify. Writes `Outcome` at each of its three exits.
- `IStatechartDispatcher.cs` / `StatechartDispatcher.cs` — modify. `Dispatch` returns `Task<DispatchOutcome>`.
- `ActivityConventions.cs` — modify. Gains `ReservedEventPrefix`.

**Chassis (`service/src/Shokunin.Web/`)**
- `ResultEndpoint.cs` — modify. The creating overload takes an explicit success status.

**SharedKernel (`service/src/Shokunin.SharedKernel/`)**
- `ResourceId.cs` — new. The id guard `EntityId` currently owns privately, with a caller-supplied label.

**Entities module (`service/src/Shokunin.Modules.Entities/`)**
- `Domain/EntityId.cs` — modify. Delegates to `ResourceId`.
- `Domain/CommandId.cs` — new. Delegates to `ResourceId`.
- `Domain/CommandRecord.cs` — new. The record, the status enum, and `ICommandStore`.
- `Domain/CommandFingerprint.cs` — new. Canonical-JSON SHA-256.
- `Domain/CommandSubmitter.cs` — new. The whole intake decision tree.
- `Domain/CommandReader.cs` — new. The point read behind `GET /v1/commands/{id}`.
- `Transport/SubmitCommandEndpoint.cs`, `Transport/GetCommandEndpoint.cs`, `Transport/CommandContracts.cs` — new.
- `EntitiesModule.cs` — modify. Registers the two new domain services.

**Entities persistence (new assemblies, mirroring `Shokunin.Modules.Definitions.Persistence.*`)**
- `service/src/Shokunin.Modules.Entities.Persistence.Postgres/` — `CommandsDbContext.cs` (context + `CommandRow` + `CommandsSchema`), `CommandsDesignTimeFactory.cs`, `EntitiesPostgresRegistration.cs`, `PgCommandStore.cs`, `Migrations/`.
- `service/src/Shokunin.Modules.Entities.Persistence.Mongo/` — `CommandDocument.cs`, `MongoCommandsSchemaInitializer.cs`, `EntitiesMongoRegistration.cs`, `MongoCommandStore.cs`.

**Host (`service/src/Shokunin.Host/HostComposition.cs`)** — modify. Both new registrations on the existing reviewed branch.

**Tests**
- `engine/tests/Shokunin.Statecharts.Durable.Tests/DispatchTelemetryTests.cs` — modify. Paired return-value assertions.
- `service/tests/Shokunin.IntegrationTests/` — new: `CommandIdTests.cs`, `CommandFingerprintTests.cs`, `CommandStoreContractTests.cs`, `PostgresCommandStoreTests.cs`, `MongoCommandStoreTests.cs`, `CommandsModelDriftTests.cs`, `CommandIntakeTests.cs`.

---

## Task 1: Dispatch returns its verdict

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Durable/DispatchOutcome.cs`
- Modify: `engine/src/Shokunin.Statecharts/Durable/StateEventInput.cs`
- Modify: `engine/src/Shokunin.Statecharts/Durable/ApplyTransitionStep.cs`
- Modify: `engine/src/Shokunin.Statecharts/Durable/IStatechartDispatcher.cs`
- Modify: `engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs`
- Test: `engine/tests/Shokunin.Statecharts.Durable.Tests/DispatchTelemetryTests.cs`

**Interfaces:**
- Consumes: nothing from earlier tasks.
- Produces: `public enum DispatchOutcome { Transitioned, DroppedUnhandled, DroppedStale, Failed, Error }` in namespace `Shokunin.Statecharts.Durable`; `Task<DispatchOutcome> IStatechartDispatcher.Dispatch(string entityId, StateEvent evt)`; `StateEventInput.Outcome` of type `DispatchOutcome?`.

- [ ] **Step 1: Write the failing tests**

Open `engine/tests/Shokunin.Statecharts.Durable.Tests/DispatchTelemetryTests.cs`. It already drives all four paths. Add a returned-value assertion to each existing fact, immediately after the `Dispatch` call, keeping every existing span assertion in place.

In the stale-event fact (the one dispatching `new StateEvent("deploy.timed-out", ArmedSeq: 4)` against an entity that has moved on), change the call and add the assertion:

```csharp
var outcome = await dispatcher.Dispatch("f1", new StateEvent("deploy.timed-out", ArmedSeq: 4));

outcome.Should().Be(
    DispatchOutcome.DroppedStale,
    "the returned verdict must agree with the span tag, not merely coexist with it");
```

In the committed-transition fact (dispatching `new StateEvent("prd.approved", By: "user:pm")` against a healthy entity):

```csharp
var outcome = await dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

outcome.Should().Be(DispatchOutcome.Transitioned);
```

In the terminating fact (the one whose `act` currently expects the `Terminated` path), replace the `act` form with a direct call and assert:

```csharp
var outcome = await dispatcher.Dispatch("t1", new StateEvent("prd.approved", By: "user:pm"));

outcome.Should().Be(DispatchOutcome.Error);
```

Then add one new fact to the same class for the unhandled path, which the telemetry suite covers only through `DispatchLoggingTests` today:

```csharp
[Fact]
public async Task An_unhandled_event_returns_DroppedUnhandled()
{
    // Arrange the same way the sibling facts in this class do: create an entity through the
    // fixture's dispatcher, then dispatch an event no state handles.
    var outcome = await dispatcher.Dispatch("f1", new StateEvent("totally.unhandled", By: "user:x"));

    outcome.Should().Be(
        DispatchOutcome.DroppedUnhandled,
        "the unhandled drop is decided inside ApplyTransitionStep and must reach the caller");
}
```

Match the surrounding facts' fixture/arrangement style exactly — read the neighbours in that file and mirror how they create their entity and obtain `dispatcher`.

- [ ] **Step 2: Run the tests and verify they fail**

- Run: `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests -maxcpucount:1`
- Expected: FAIL to compile — `DispatchOutcome` does not exist, and `Dispatch` returns `Task`, not `Task<DispatchOutcome>`.

- [ ] **Step 3: Add the outcome enum**

Create `engine/src/Shokunin.Statecharts/Durable/DispatchOutcome.cs`:

```csharp
namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The verdict of one <see cref="IStatechartDispatcher.Dispatch"/> call. This is ADR-0024's outcome
/// vocabulary as a RETURN VALUE rather than only an Activity tag: HTTP command intake has to record
/// what happened to an event, and a span tag is not readable by the caller that produced it.
/// </summary>
/// <remarks>
/// The members are named against StatechartDiagnostics.Outcomes' frozen strings, and
/// <see cref="TagFor"/> is the single mapping between them, so the tag and the return value cannot
/// drift apart by copy-paste -- the same argument ADR-0024 makes for freezing the tag keys in one
/// place. <see cref="Failed"/> has no tag of its own: the activity-failed mark is a committed,
/// seq-fenced write, so it reports the transitioned tag while remaining distinguishable to a caller.
/// </remarks>
public enum DispatchOutcome
{
    /// <summary>A guarded transition resolved and its seq-fenced write committed.</summary>
    Transitioned,

    /// <summary>No transition matched the event in the entity's current state. No write occurred.</summary>
    DroppedUnhandled,

    /// <summary>The epoch gate dropped an armed event because the entity had already moved on.</summary>
    DroppedStale,

    /// <summary>An activity-failed event with no domain transition marked the entity Failed.</summary>
    Failed,

    /// <summary>A step failed and the transition instance terminated. The entity was not advanced.</summary>
    Error,
}
```

- [ ] **Step 4: Add the tag mapping to StatechartDiagnostics**

Modify `engine/src/Shokunin.Statecharts/Diagnostics/StatechartDiagnostics.cs`. Inside the existing `Outcomes` class, add the single mapping:

```csharp
        /// <summary>The one mapping between the returned verdict and this frozen tag vocabulary.
        /// Lives here, beside the constants, so a new outcome cannot acquire a second spelling.</summary>
        public static string TagFor(Shokunin.Statecharts.Durable.DispatchOutcome outcome) => outcome switch
        {
            Shokunin.Statecharts.Durable.DispatchOutcome.Transitioned => Transitioned,
            Shokunin.Statecharts.Durable.DispatchOutcome.Failed => Transitioned,
            Shokunin.Statecharts.Durable.DispatchOutcome.DroppedUnhandled => DroppedUnhandled,
            Shokunin.Statecharts.Durable.DispatchOutcome.DroppedStale => DroppedStale,
            _ => Error,
        };
```

- [ ] **Step 5: Add the Outcome member to StateEventInput**

Modify `engine/src/Shokunin.Statecharts/Durable/StateEventInput.cs`. Add the member constant beside the existing ones:

```csharp
    private const string OutcomeMember = "outcome";
```

And the property, following `PostWriteSeq`'s existing null-handling shape exactly:

```csharp
    /// <summary>
    /// Written by <see cref="ApplyTransitionStep"/> at each of its exits and read back by
    /// <see cref="StatechartDispatcher"/> off the returned instance's data -- the same instance-JObject
    /// hand-off channel <see cref="PostWriteSeq"/> already rides. Null until the step sets it, which is
    /// how the dispatcher tells "the step never ran" from any verdict the step reached.
    /// </summary>
    /// <remarks>
    /// Stored as the enum's NAME, never its ordinal. An ordinal makes reordering the enum a silent
    /// misreading of every in-flight instance, and workflow data outlives a deployment.
    /// </remarks>
    public DispatchOutcome? Outcome
    {
        get
        {
            var token = _data[OutcomeMember];
            if (token is null || token.Type == JTokenType.Null) return null;
            return Enum.TryParse<DispatchOutcome>(token.Value<string>(), out var parsed) ? parsed : null;
        }
        set => _data[OutcomeMember] = value is null ? JValue.CreateNull() : new JValue(value.Value.ToString());
    }
```

Add `using System;` to the file if it is not already present.

- [ ] **Step 6: Write the outcome at each ApplyTransitionStep exit**

Modify `engine/src/Shokunin.Statecharts/Durable/ApplyTransitionStep.cs`. Three exits, each already distinct in the file.

In the activity-failed branch, beside the existing `input.PostWriteSeq = null;`:

```csharp
                input.PostWriteSeq = null;
                input.Outcome = DispatchOutcome.Failed;
```

In the unhandled branch, beside its `input.PostWriteSeq = null;`:

```csharp
            input.PostWriteSeq = null;
            input.Outcome = DispatchOutcome.DroppedUnhandled;
```

On the committed path, immediately after `input.PostWriteSeq = entity.Seq + 1;` and before `StampCommitted` — the same ordering discipline the existing comment describes, where the verdict is recorded only once `SaveWithLog` has committed:

```csharp
        input.PostWriteSeq = entity.Seq + 1;
        input.Outcome = DispatchOutcome.Transitioned;
```

- [ ] **Step 7: Change the port and the dispatcher**

Modify `engine/src/Shokunin.Statecharts/Durable/IStatechartDispatcher.cs`. Change the `Dispatch` signature and extend its documentation:

```csharp
    /// <returns>
    /// The verdict for this event (ADR-0024's outcome vocabulary). This is the value HTTP command
    /// intake records; it is NOT a promise that downstream work finished. A launched activity and an
    /// armed deadline both run off this stack after <see cref="DispatchOutcome.Transitioned"/> is
    /// returned.
    /// </returns>
    Task<DispatchOutcome> Dispatch(string entityId, StateEvent evt);
```

Modify `engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs`. Change the signature to `public async Task<DispatchOutcome> Dispatch(...)`, and return at each existing exit. In the epoch-gate drop, replace the bare `return;`:

```csharp
                return DispatchOutcome.DroppedStale; // dropped under the lock -- no transition
```

In the `Terminated` branch, after the existing warning log:

```csharp
            return DispatchOutcome.Error;
        }

        // The step's own verdict, read back off the instance data the sync runner returned -- the same
        // channel PostWriteSeq uses. A null here means ApplyTransitionStep never reached any of its
        // exits, which the Terminated check above should already have caught; Error is the honest
        // answer rather than a cheerful default.
        return new StateEventInput((JObject)instance.Data).Outcome ?? DispatchOutcome.Error;
```

Leave the unknown-entity `throw` exactly as it is: an unknown entity is a bad request, not an outcome.

- [ ] **Step 8: Fix the two in-repo call sites**

Neither cares about the value. In `engine/src/Shokunin.Statecharts/Durable/ActivityOutcomeDispatcher.cs`, the awaited call at line ~71 needs no change (an awaited `Task<T>` used as a statement compiles). The non-awaited call at line ~81 is already discarded with `_ =` and also needs no change. In `engine/src/Shokunin.Statecharts/Durable/EscalationDispatchStep.cs`, the awaited call needs no change.

Build to confirm rather than assuming: if the compiler reports an unused-value or conversion error at any of these sites, prefix the call with `_ = ` there and nowhere else.

- [ ] **Step 9: Run the tests and verify they pass**

- Run: `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests -maxcpucount:1`
- Expected: PASS, including every pre-existing span assertion. If a span assertion broke, the tag mapping in Step 4 is wrong — fix the mapping, never the assertion.

- [ ] **Step 10: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS. This is a public engine interface change; anything that consumed `Dispatch` must still compile and pass.

- [ ] **Step 11: Commit**

```bash
git add engine/src/Shokunin.Statecharts engine/tests/Shokunin.Statecharts.Durable.Tests
git commit -m "feat(statecharts): return the dispatch verdict instead of only tracing it"
```

---

## Task 2: The chassis learns 202

**Files:**
- Modify: `service/src/Shokunin.Web/ResultEndpoint.cs`
- Test: `service/tests/Shokunin.IntegrationTests/` (covered by Task 9's endpoint facts; this task's own verification is the existing suite staying green)

**Interfaces:**
- Consumes: nothing.
- Produces: `protected Task SendResultAsync<T>(Result<T> result, Func<T, TResponse> map, Func<T, string?> createdLocation, int createdStatus, CancellationToken ct)`.

- [ ] **Step 1: Add the overload**

Modify `service/src/Shokunin.Web/ResultEndpoint.cs`. Change the existing three-argument creating overload into a delegating one and add the status-carrying implementation:

```csharp
    /// <summary>The creating overload, defaulting to 201. See the four-argument overload for why the
    /// status is a parameter rather than a constant.</summary>
    protected Task SendResultAsync<T>(
        Result<T> result, Func<T, TResponse> map, Func<T, string?> createdLocation, CancellationToken ct) =>
        SendResultAsync(result, map, createdLocation, 201, ct);

    /// <summary>
    /// The creating overload with an explicit success status. 201 means "this resource now exists and
    /// is complete"; 202 means "this submission is recorded and its consequences are still unfolding",
    /// which is what command intake answers even when the transition itself already committed, because
    /// the activity it launched has not.
    /// </summary>
    /// <remarks>
    /// A parameter rather than a second endpoint base type, deliberately: SK0001 exists to keep every
    /// endpoint's status mapping in this one class, and a sibling AcceptedEndpoint would give that
    /// story two homes. <paramref name="createdLocation"/> returning null still sends 200 regardless of
    /// <paramref name="createdStatus"/> -- the status applies to a success that created something.
    /// </remarks>
    protected async Task SendResultAsync<T>(
        Result<T> result,
        Func<T, TResponse> map,
        Func<T, string?> createdLocation,
        int createdStatus,
        CancellationToken ct)
    {
        if (result.IsSuccess)
        {
            var location = createdLocation(result.Value!);
            if (location is null)
            {
                await Send.OkAsync(map(result.Value!), ct);
                return;
            }

            HttpContext.Response.Headers.Location = location;
            await Send.ResponseAsync(map(result.Value!), createdStatus, ct);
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
```

Delete the old body (it is now the four-argument overload). Keep the two-argument `SendResultAsync` untouched.

- [ ] **Step 2: Run the suite and verify nothing regressed**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1`
- Expected: PASS. Every existing creating call site still sends 201, because the three-argument overload now delegates with 201.

- [ ] **Step 3: Commit**

```bash
git add service/src/Shokunin.Web/ResultEndpoint.cs
git commit -m "feat(web): let a creating endpoint choose its success status"
```

---

## Task 3: One id guard, two callers

**Files:**
- Create: `service/src/Shokunin.SharedKernel/ResourceId.cs`
- Modify: `service/src/Shokunin.Modules.Entities/Domain/EntityId.cs`
- Create: `service/src/Shokunin.Modules.Entities/Domain/CommandId.cs`
- Test: `service/tests/Shokunin.IntegrationTests/CommandIdTests.cs`

**Interfaces:**
- Consumes: `Result<T>` and `Error` from `Shokunin.SharedKernel`.
- Produces: `ResourceId.MaxLength` (int, 200) and `ResourceId.Validate(string? value, string label)` returning `Result<string>`; `CommandId.Validate(string?)` returning `Result<string>`. `EntityId.Validate` and `EntityId.MaxLength` keep their exact existing signatures and behavior.

- [ ] **Step 1: Write the failing test**

Create `service/tests/Shokunin.IntegrationTests/CommandIdTests.cs`. It mirrors `EntityIdTests` because the guard is the same guard:

```csharp
using FluentAssertions;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>A command id is a route segment and a Postgres column, so it carries both hazards an
/// entity id does: the 200-character cap the two providers disagree about, and a '/' that breaks
/// /v1/commands/{id}.</summary>
public class CommandIdTests
{
    [Theory]
    [InlineData("cmd-1234")]
    [InlineData("a")]
    public void Accepts_a_client_supplied_id(string id) =>
        CommandId.Validate(id).IsSuccess.Should().BeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has/slash")]
    public void Rejects_an_unusable_id(string? id)
    {
        var result = CommandId.Validate(id);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.Validation);
    }

    [Fact]
    public void Rejects_an_id_longer_than_two_hundred_characters() =>
        CommandId.Validate(new string('a', 201)).IsSuccess.Should().BeFalse();

    [Fact]
    public void Accepts_an_id_of_exactly_two_hundred_characters() =>
        CommandId.Validate(new string('a', 200)).IsSuccess.Should().BeTrue();

    [Fact]
    public void Names_itself_in_its_rejection_message() =>
        CommandId.Validate(null).Error!.Message.Should().Contain("command id");
}
```

- [ ] **Step 2: Run it and verify it fails**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~CommandIdTests -maxcpucount:1`
- Expected: FAIL to compile — `CommandId` does not exist.

- [ ] **Step 3: Extract the shared guard**

Create `service/src/Shokunin.SharedKernel/ResourceId.cs`:

```csharp
namespace Shokunin.SharedKernel;

/// <summary>
/// The guard every client-supplied id in this service passes through. One implementation, because the
/// hazards are identical wherever such an id appears: Postgres caps these columns at 200 characters
/// while Mongo caps them by index-key length, so an unguarded long id is a 22001 string-data
/// truncation surfacing as a 500 on one provider and a clean success on the other; and a '/' breaks
/// any route that carries the id as a segment.
/// </summary>
/// <remarks>
/// The limit counts CHARACTERS, not bytes, deliberately. Both providers clear 200 characters even for
/// multi-byte UTF-8, and rewriting this as a byte count would silently change what passes.
/// The <c>label</c> is only ever used to build the message, so a caller cannot accidentally change
/// what is legal by naming itself differently.
/// </remarks>
public static class ResourceId
{
    public const int MaxLength = 200;

    public static Result<string> Validate(string? id, string label)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Error.Validation($"A {label} is required.");

        if (id.Length > MaxLength)
            return Error.Validation($"A {label} may be at most {MaxLength} characters.");

        if (id.Contains('/'))
            return Error.Validation($"A {label} may not contain '/'.");

        return id;
    }
}
```

- [ ] **Step 4: Point EntityId at it, changing no behavior**

Replace the body of `service/src/Shokunin.Modules.Entities/Domain/EntityId.cs`, keeping the type, its `MaxLength` constant, and its `Validate` signature exactly as they were:

```csharp
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// The one guard on a caller-supplied entity id. The rules themselves live in
/// <see cref="ResourceId"/>, because a command id carries the identical hazards and two copies of a
/// guard drift apart exactly when it matters.
/// </summary>
public static class EntityId
{
    public const int MaxLength = ResourceId.MaxLength;

    public static Result<string> Validate(string? id) => ResourceId.Validate(id, "entity id");
}
```

- [ ] **Step 5: Add CommandId**

Create `service/src/Shokunin.Modules.Entities/Domain/CommandId.cs`:

```csharp
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// The guard on a client-supplied command id. A command id is globally scoped rather than scoped per
/// entity, because /v1/commands/{id} is a top-level route and must address exactly one thing.
/// </summary>
public static class CommandId
{
    public const int MaxLength = ResourceId.MaxLength;

    public static Result<string> Validate(string? id) => ResourceId.Validate(id, "command id");
}
```

- [ ] **Step 6: Run both id suites and verify they pass**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter "FullyQualifiedName~CommandIdTests|FullyQualifiedName~EntityIdTests" -maxcpucount:1`
- Expected: PASS. `EntityIdTests` must pass UNCHANGED — it was not edited, and that is the proof this was a refactor rather than a behavior change.

- [ ] **Step 7: Commit**

```bash
git add service/src/Shokunin.SharedKernel/ResourceId.cs service/src/Shokunin.Modules.Entities/Domain service/tests/Shokunin.IntegrationTests/CommandIdTests.cs
git commit -m "refactor(entities): share one id guard between entity and command ids"
```

---

## Task 4: The command port and its fingerprint

**Files:**
- Create: `service/src/Shokunin.Modules.Entities/Domain/CommandRecord.cs`
- Create: `service/src/Shokunin.Modules.Entities/Domain/CommandFingerprint.cs`
- Test: `service/tests/Shokunin.IntegrationTests/CommandFingerprintTests.cs`

**Interfaces:**
- Consumes: `Result<T>`, `Error`, `Unit` from `Shokunin.SharedKernel`; `JObject` from Newtonsoft.
- Produces:
  - `public enum CommandStatus { Pending, Applied, DroppedUnhandled, DroppedStale, Error }`
  - `public sealed record CommandRecord(string CommandId, string EntityId, string EventType, string Fingerprint, long PreDispatchSeq, CommandStatus Status, string? Detail, DateTime CreatedUtc, DateTime? ResolvedUtc)`
  - `public interface ICommandStore` with `Task<CommandRecord?> Read(string, CancellationToken)`, `Task<Result<Unit>> Create(CommandRecord, CancellationToken)`, `Task<Result<Unit>> Resolve(string, CommandStatus, string?, DateTime, CancellationToken)`
  - `public static string CommandFingerprint.Of(string entityId, string eventType, JObject? payload)`

Note on time types: `DateTime` in UTC, matching `DefinitionRecord`'s `CreatedUtc` and the `DateTime.SpecifyKind(..., DateTimeKind.Utc)` round-trip both existing stores use. Do NOT use `DateTimeOffset` here — it would be the only one in the module's persisted shapes and both providers would need new handling.

- [ ] **Step 1: Write the failing test**

Create `service/tests/Shokunin.IntegrationTests/CommandFingerprintTests.cs`:

```csharp
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Shokunin.Modules.Entities.Domain;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The fingerprint decides whether a replay is a true retry or a reused idempotency key, so what it
/// treats as "the same request" is a correctness property, not a hashing detail.
/// </summary>
public class CommandFingerprintTests
{
    [Fact]
    public void Is_stable_for_the_same_request()
    {
        var a = CommandFingerprint.Of("E1", "prd.approved", JObject.Parse("""{"note":"ok"}"""));
        var b = CommandFingerprint.Of("E1", "prd.approved", JObject.Parse("""{"note":"ok"}"""));

        a.Should().Be(b);
    }

    [Fact]
    public void Ignores_property_order()
    {
        // A proxy or a differently-configured serializer may reorder keys on a retry. Treating that as
        // a different request would 409 the exact retry idempotency exists to serve.
        var a = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"x":1,"y":2}"""));
        var b = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"y":2,"x":1}"""));

        a.Should().Be(b);
    }

    [Fact]
    public void Ignores_whitespace()
    {
        var a = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"x":1}"""));
        var b = CommandFingerprint.Of("E1", "e", JObject.Parse("{\n  \"x\" : 1\n}"));

        a.Should().Be(b);
    }

    [Fact]
    public void Ignores_nested_property_order_too()
    {
        var a = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"o":{"x":1,"y":2}}"""));
        var b = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"o":{"y":2,"x":1}}"""));

        a.Should().Be(b);
    }

    [Fact]
    public void Respects_array_order()
    {
        // Arrays are ordered by meaning; sorting them would make two genuinely different payloads
        // indistinguishable and let a reused key silently pass as a replay.
        var a = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"a":[1,2]}"""));
        var b = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"a":[2,1]}"""));

        a.Should().NotBe(b);
    }

    [Fact]
    public void Differs_on_entity_id() =>
        CommandFingerprint.Of("E1", "e", null).Should().NotBe(CommandFingerprint.Of("E2", "e", null));

    [Fact]
    public void Differs_on_event_type() =>
        CommandFingerprint.Of("E1", "a", null).Should().NotBe(CommandFingerprint.Of("E1", "b", null));

    [Fact]
    public void Distinguishes_an_absent_payload_from_an_empty_one() =>
        CommandFingerprint.Of("E1", "e", null).Should().NotBe(CommandFingerprint.Of("E1", "e", new JObject()));

    [Fact]
    public void Fits_the_stored_column() =>
        CommandFingerprint.Of("E1", "e", null).Length.Should().Be(64, "SHA-256 as lowercase hex");
}
```

- [ ] **Step 2: Run it and verify it fails**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~CommandFingerprintTests -maxcpucount:1`
- Expected: FAIL to compile — `CommandFingerprint` does not exist.

- [ ] **Step 3: Write the fingerprint**

Create `service/src/Shokunin.Modules.Entities/Domain/CommandFingerprint.cs`:

```csharp
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// Identifies "the same command submission" for idempotency: a replay whose fingerprint matches is a
/// true retry and returns the stored outcome, while one that differs is a reused idempotency key and
/// is rejected rather than answered with someone else's result.
/// </summary>
/// <remarks>
/// Hashed over CANONICAL JSON -- recursively key-sorted, whitespace-free -- rather than over the raw
/// request bytes. A proxy or a differently-configured serializer that reorders keys or reflows
/// whitespace would otherwise make an identical retry look like different work, and an idempotency
/// mechanism that fails on the exact retry it exists to serve is worse than none.
/// Arrays are NOT sorted: their order carries meaning, and sorting them would make two genuinely
/// different payloads share a fingerprint, which is the failure that actually loses data.
/// </remarks>
public static class CommandFingerprint
{
    public static string Of(string entityId, string eventType, JObject? payload)
    {
        // A separator that cannot appear in an id (ResourceId rejects '/'), so ("a/b", "c") and
        // ("a", "b/c") cannot collide by concatenation.
        var canonical = payload is null ? "null" : JsonConvert.SerializeObject(Canonicalize(payload), Formatting.None);
        var material = $"{entityId}/{eventType}/{canonical}";

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    private static JToken Canonicalize(JToken token) => token switch
    {
        JObject o => new JObject(
            o.Properties()
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => new JProperty(p.Name, Canonicalize(p.Value)))),
        JArray a => new JArray(a.Select(Canonicalize)),
        _ => token,
    };
}
```

- [ ] **Step 4: Write the record and the port**

Create `service/src/Shokunin.Modules.Entities/Domain/CommandRecord.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>The client-visible lifecycle of one submitted command. Pending is the only non-terminal
/// value; the other four are ADR-0024's dispatch verdicts made client-visible.</summary>
public enum CommandStatus
{
    Pending,
    Applied,
    DroppedUnhandled,
    DroppedStale,
    Error,
}

/// <summary>
/// One durable command submission. <see cref="PreDispatchSeq"/> is the entity's Seq as read
/// immediately before dispatch, and is what makes recovery of a Pending row safe: if the entity has
/// not moved, nothing committed and a re-dispatch cannot double-apply; if it has, the outcome is
/// unknowable and the row resolves to Error rather than re-applying an event that may already have
/// landed.
/// </summary>
public sealed record CommandRecord(
    string CommandId,
    string EntityId,
    string EventType,
    string Fingerprint,
    long PreDispatchSeq,
    CommandStatus Status,
    string? Detail,
    DateTime CreatedUtc,
    DateTime? ResolvedUtc);

/// <summary>
/// The commands table, behind the same per-provider adapter shape every other cross-provider port
/// uses (ADR-0021). Proven by one shared contract suite run against real Postgres and real Mongo.
/// </summary>
/// <remarks>
/// Every expected failure is a modeled Result, never an exception -- the convention IDefinitionStore
/// established for module ports. The engine's own IEntityStore throws ConcurrencyException instead,
/// because it predates that convention and serves a different layer; do not copy it here.
/// </remarks>
public interface ICommandStore
{
    /// <summary>The stored command, or null when this id has never been submitted.</summary>
    Task<CommandRecord?> Read(string commandId, CancellationToken ct);

    /// <summary>
    /// Writes a new command. A duplicate command id returns <see cref="Error.Conflict"/> rather than
    /// overwriting: the uniqueness of the id is the arbiter when two first-uses of one id race, and
    /// the loser recovers by re-reading and taking the replay path.
    /// </summary>
    Task<Result<Unit>> Create(CommandRecord record, CancellationToken ct);

    /// <summary>Moves a command to a terminal status. Returns NotFound for an unknown id.</summary>
    Task<Result<Unit>> Resolve(
        string commandId, CommandStatus status, string? detail, DateTime resolvedUtc, CancellationToken ct);
}
```

- [ ] **Step 5: Run the fingerprint tests and verify they pass**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~CommandFingerprintTests -maxcpucount:1`
- Expected: PASS, all nine facts.

- [ ] **Step 6: Commit**

```bash
git add service/src/Shokunin.Modules.Entities/Domain service/tests/Shokunin.IntegrationTests/CommandFingerprintTests.cs
git commit -m "feat(entities): add the command store port and its request fingerprint"
```

---

## Task 5: The Postgres adapter

**Files:**
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Postgres/Shokunin.Modules.Entities.Persistence.Postgres.csproj`
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Postgres/CommandsDbContext.cs`
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Postgres/CommandsDesignTimeFactory.cs`
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Postgres/PgCommandStore.cs`
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Postgres/EntitiesPostgresRegistration.cs`
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Postgres/Migrations/` (generated)
- Test: `service/tests/Shokunin.IntegrationTests/CommandsModelDriftTests.cs`

**Interfaces:**
- Consumes: `ICommandStore`, `CommandRecord`, `CommandStatus` (Task 4).
- Produces: `CommandsDbContext`, `CommandRow`, `CommandsSchema.HistoryTable` / `.MigrationsAssembly` / `.ProbeTable`, `PgCommandStore`, `IServiceCollection.AddEntitiesPostgresPersistence(string connectionString)`.

- [ ] **Step 1: Create the project and wire it into the solution**

```bash
dotnet new classlib -o service/src/Shokunin.Modules.Entities.Persistence.Postgres -f net10.0
rm service/src/Shokunin.Modules.Entities.Persistence.Postgres/Class1.cs
dotnet sln Shokunin.sln add service/src/Shokunin.Modules.Entities.Persistence.Postgres
```

Replace the generated `.csproj` with this, mirroring the Definitions sibling exactly (the repo uses central package management, so no `Version` attributes, and no `TargetFramework` — it comes from `Directory.Build.props`):

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <ItemGroup>
    <PackageReference Include="Microsoft.EntityFrameworkCore" />
    <PackageReference Include="Microsoft.EntityFrameworkCore.Design">
      <PrivateAssets>all</PrivateAssets>
      <IncludeAssets>runtime; build; native; contentfiles; analyzers; buildtransitive</IncludeAssets>
    </PackageReference>
    <PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="..\Shokunin.Modules.Entities\Shokunin.Modules.Entities.csproj" />
    <ProjectReference Include="..\..\..\engine\src\Shokunin.Persistence.Abstractions\Shokunin.Persistence.Abstractions.csproj" />
    <ProjectReference Include="..\..\..\engine\src\Shokunin.Persistence.EntityFramework\Shokunin.Persistence.EntityFramework.csproj" />
    <ProjectReference Include="..\..\..\engine\src\Shokunin.Persistence.Postgres\Shokunin.Persistence.Postgres.csproj" />
  </ItemGroup>

</Project>
```

Compare against `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/Shokunin.Modules.Definitions.Persistence.Postgres.csproj` and match anything that differs — that file is the source of truth for this shape.

- [ ] **Step 2: Write the context, row, and schema constants**

Create `service/src/Shokunin.Modules.Entities.Persistence.Postgres/CommandsDbContext.cs`:

```csharp
using Microsoft.EntityFrameworkCore;

namespace Shokunin.Modules.Entities.Persistence.Postgres;

/// <summary>
/// The commands table's own EF context, against the SAME physical database every other context uses
/// (ADR-0021's one store for all data). Its own migrations and its own history table: two contexts
/// sharing one history table would each read the other's rows as their own and skip real migrations
/// (ADR-0029).
/// </summary>
public class CommandsDbContext(DbContextOptions<CommandsDbContext> options) : DbContext(options)
{
    public DbSet<CommandRow> Commands => Set<CommandRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CommandRow>(b =>
        {
            b.ToTable("commands");

            // The command id IS the idempotency arbiter. Postgres backs the primary key with a unique
            // index, so two concurrent first-uses of one id cannot both insert: one wins and the other
            // gets SQLSTATE 23505, which PgCommandStore maps to Conflict so the caller re-reads and
            // takes the replay path. Client-supplied, so no surrogate is minted (SK0007, ADR-0030).
            b.HasKey(r => r.CommandId);

            b.Property(r => r.CommandId).HasMaxLength(200).IsRequired();
            b.Property(r => r.EntityId).HasMaxLength(200).IsRequired();
            b.Property(r => r.EventType).HasMaxLength(200).IsRequired();
            b.Property(r => r.Fingerprint).HasMaxLength(64).IsRequired();
            b.Property(r => r.PreDispatchSeq).IsRequired();
            b.Property(r => r.Status).HasMaxLength(40).IsRequired();
            b.Property(r => r.Detail).HasMaxLength(2000);
            b.Property(r => r.CreatedUtc).IsRequired();

            // Not a query optimization on today's point reads, and deliberately kept anyway: every
            // operational question about this table ("what did this entity get sent") is by entity id,
            // and Slice 4's query surface will ask it. Named explicitly so the migration and the Mongo
            // initializer declare the same thing.
            b.HasIndex(r => r.EntityId).HasDatabaseName("ix_commands_entity_id");
        });
    }
}

/// <summary>
/// EF row shape for a command. A distinct mapped type rather than the domain record itself, so this
/// context owns its persistence shape independently of the port's DTO and a domain rename fails
/// loudly here instead of silently orphaning stored rows (ADR-0029). Status is stored as its enum
/// NAME, never its ordinal: an ordinal makes reordering the enum a silent data corruption.
/// </summary>
public class CommandRow
{
    public string CommandId { get; set; } = string.Empty;
    public string EntityId { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public long PreDispatchSeq { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? ResolvedUtc { get; set; }
}

/// <summary>Migration coordinates every call site must agree on. See StatechartSchema for why these
/// are constants rather than literals repeated at each call site.</summary>
public static class CommandsSchema
{
    public const string HistoryTable = "__ef_history_commands";
    public const string MigrationsAssembly = "Shokunin.Modules.Entities.Persistence.Postgres";
    public const string ProbeTable = "commands";
}
```

Add `using System;` at the top for `DateTime`.

- [ ] **Step 3: Write the design-time factory**

Create `service/src/Shokunin.Modules.Entities.Persistence.Postgres/CommandsDesignTimeFactory.cs`:

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Shokunin.Modules.Entities.Persistence.Postgres;

/// <summary>Lets "dotnet ef migrations add" construct CommandsDbContext outside a host. The
/// connection string is design-time only and is never opened during "migrations add".</summary>
public sealed class CommandsDesignTimeFactory : IDesignTimeDbContextFactory<CommandsDbContext>
{
    public CommandsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CommandsDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_design_time;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(CommandsSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(CommandsSchema.HistoryTable);
                })
            .Options);
}
```

- [ ] **Step 4: Write the store**

Create `service/src/Shokunin.Modules.Entities.Persistence.Postgres/PgCommandStore.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Persistence.Postgres;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Persistence.Postgres;

/// <summary>
/// The Postgres half of the commands table, behaviorally identical to MongoCommandStore and proven so
/// by the shared CommandStoreContractTests suite.
/// </summary>
/// <remarks>Public rather than internal: the contract-test subclass lives in a separate test assembly
/// and constructs this type directly against a fixture-provided context, without going through DI --
/// the same reason PgDefinitionStore is public.</remarks>
public sealed class PgCommandStore(CommandsDbContext db) : ICommandStore
{
    private static readonly NpgsqlUniqueViolationClassifier Violations = new();

    public async Task<CommandRecord?> Read(string commandId, CancellationToken ct)
    {
        var row = await db.Commands.AsNoTracking().FirstOrDefaultAsync(r => r.CommandId == commandId, ct);
        return row is null ? null : ToRecord(row);
    }

    public async Task<Result<Unit>> Create(CommandRecord record, CancellationToken ct)
    {
        var row = new CommandRow
        {
            CommandId = record.CommandId,
            EntityId = record.EntityId,
            EventType = record.EventType,
            Fingerprint = record.Fingerprint,
            PreDispatchSeq = record.PreDispatchSeq,
            Status = record.Status.ToString(),
            Detail = record.Detail,
            CreatedUtc = record.CreatedUtc,
            ResolvedUtc = record.ResolvedUtc,
        };

        db.Commands.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return Unit.Value;
        }
        catch (Exception ex) when (Violations.IsUniqueViolation(ex))
        {
            // Detached before returning: EF's identity map would otherwise hand back this rejected row
            // on the caller's next read, and the caller's very next move is to re-read and replay.
            db.Entry(row).State = EntityState.Detached;
            return Error.Conflict($"command {record.CommandId} already exists");
        }
    }

    public async Task<Result<Unit>> Resolve(
        string commandId, CommandStatus status, string? detail, DateTime resolvedUtc, CancellationToken ct)
    {
        var row = await db.Commands.FirstOrDefaultAsync(r => r.CommandId == commandId, ct);
        if (row is null)
        {
            return Error.NotFound($"command {commandId} not found");
        }

        row.Status = status.ToString();
        row.Detail = detail;
        row.ResolvedUtc = resolvedUtc;
        await db.SaveChangesAsync(ct);
        return Unit.Value;
    }

    private static CommandRecord ToRecord(CommandRow r) => new(
        r.CommandId,
        r.EntityId,
        r.EventType,
        r.Fingerprint,
        r.PreDispatchSeq,
        Enum.Parse<CommandStatus>(r.Status),
        r.Detail,
        DateTime.SpecifyKind(r.CreatedUtc, DateTimeKind.Utc),
        r.ResolvedUtc is { } resolved ? DateTime.SpecifyKind(resolved, DateTimeKind.Utc) : null);
}
```

- [ ] **Step 5: Write the registration**

Create `service/src/Shokunin.Modules.Entities.Persistence.Postgres/EntitiesPostgresRegistration.cs`:

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Postgres;

namespace Shokunin.Modules.Entities.Persistence.Postgres;

/// <summary>
/// The Postgres half of the Entities module's store split (ADR-0021, ADR-0029): registers the module's
/// own CommandsDbContext against the SAME physical database the EF/Postgres adapter points its own
/// context at, plus PgCommandStore and this context's ISchemaInitializer. Called explicitly from the
/// composition root, never through an auto-discovered IModule.
/// </summary>
public static class EntitiesPostgresRegistration
{
    public static IServiceCollection AddEntitiesPostgresPersistence(
        this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<CommandsDbContext>(o => o.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(CommandsSchema.MigrationsAssembly);
            npgsql.MigrationsHistoryTable(CommandsSchema.HistoryTable);
        }));

        services.AddScoped<ISchemaInitializer>(sp =>
            new EfSchemaInitializer<CommandsDbContext>(
                sp.GetRequiredService<CommandsDbContext>(), CommandsSchema.ProbeTable));

        services.AddScoped<ICommandStore, PgCommandStore>();
        return services;
    }
}
```

- [ ] **Step 6: Generate the migration**

Build first, so the project exists on disk for the EF tooling:

```bash
dotnet build service/src/Shokunin.Modules.Entities.Persistence.Postgres -maxcpucount:1
```

Then generate. The `--msbuildprojectextensionspath` flag is REQUIRED on this first call against a brand-new project — without it the command fails with `MSB4057: The target "GetEFProjectMetadata" does not exist in the project`, because `UseArtifactsOutput=true` puts the import path under `artifacts/obj/` while `dotnet-ef` writes its generated targets to the project's local `obj/`:

```bash
dotnet ef migrations add InitialCreate \
  --project service/src/Shokunin.Modules.Entities.Persistence.Postgres \
  --msbuildprojectextensionspath artifacts/obj/Shokunin.Modules.Entities.Persistence.Postgres
```

Read the generated migration and confirm it creates the `commands` table, the primary key on `command_id`, and `ix_commands_entity_id`. If the index is absent, the model and migration disagree and Step 8 will catch it — but read it now rather than finding out later.

- [ ] **Step 7: Write the drift gate fact**

Create `service/tests/Shokunin.IntegrationTests/CommandsModelDriftTests.cs`:

```csharp
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Entities.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The model-drift gate on the Entities module's own context -- the fourth context this repo
/// owns. The primary key on CommandId is the idempotency arbiter and ix_commands_entity_id is a real
/// index, and both are exactly the kind of change EF emits no SQL for, so a migration that omits them
/// would leave the suite green and the constraint absent.</summary>
public class CommandsModelDriftTests
{
    [Fact]
    public void CommandsDbContext_model_matches_its_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<CommandsDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_model_drift;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(CommandsSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(CommandsSchema.HistoryTable);
                })
            .Options;

        using var db = new CommandsDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }
}
```

Add the project reference so the test project can see the new assembly. In `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`, beside the existing Definitions persistence references:

```xml
    <ProjectReference Include="..\..\src\Shokunin.Modules.Entities.Persistence.Postgres\Shokunin.Modules.Entities.Persistence.Postgres.csproj" />
```

- [ ] **Step 8: Run the drift fact and verify it passes**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~CommandsModelDriftTests -maxcpucount:1`
- Expected: PASS. A failure here names the missing operations — regenerate the migration rather than editing the snapshot.

- [ ] **Step 9: Commit**

```bash
git add service/src/Shokunin.Modules.Entities.Persistence.Postgres service/tests/Shokunin.IntegrationTests Shokunin.sln
git commit -m "feat(entities): add the Postgres command store and its migration"
```

---

## Task 6: The Mongo adapter

**Files:**
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Mongo/Shokunin.Modules.Entities.Persistence.Mongo.csproj`
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Mongo/CommandDocument.cs`
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Mongo/MongoCommandsSchemaInitializer.cs`
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Mongo/MongoCommandStore.cs`
- Create: `service/src/Shokunin.Modules.Entities.Persistence.Mongo/EntitiesMongoRegistration.cs`

**Interfaces:**
- Consumes: `ICommandStore`, `CommandRecord`, `CommandStatus` (Task 4).
- Produces: `CommandDocument`, `MongoCommandsSchemaInitializer`, `MongoCommandStore`, `IServiceCollection.AddEntitiesMongoPersistence()`.

- [ ] **Step 1: Create the project and wire it into the solution**

```bash
dotnet new classlib -o service/src/Shokunin.Modules.Entities.Persistence.Mongo -f net10.0
rm service/src/Shokunin.Modules.Entities.Persistence.Mongo/Class1.cs
dotnet sln Shokunin.sln add service/src/Shokunin.Modules.Entities.Persistence.Mongo
```

Replace the generated `.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <ItemGroup>
    <PackageReference Include="MongoDB.Driver" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="..\Shokunin.Modules.Entities\Shokunin.Modules.Entities.csproj" />
    <ProjectReference Include="..\..\..\engine\src\Shokunin.Persistence.Abstractions\Shokunin.Persistence.Abstractions.csproj" />
  </ItemGroup>

</Project>
```

- [ ] **Step 2: Write the document**

Create `service/src/Shokunin.Modules.Entities.Persistence.Mongo/CommandDocument.cs`:

```csharp
using System;
using MongoDB.Bson.Serialization.Attributes;

namespace Shokunin.Modules.Entities.Persistence.Mongo;

/// <summary>
/// The stored shape of a command, kept distinct from the domain record the same way PgCommandStore's
/// CommandRow is (ADR-0029). Element names are explicit rather than driver-inferred: without them the
/// domain type IS the persistence schema, and renaming a property silently orphans every stored
/// document instead of failing. EntityInstance and TransitionRecord are still mapped directly and are
/// recorded in ROADMAP.md as a known gap -- that is a warning, not a precedent to extend.
/// </summary>
/// <remarks>
/// The _id is the client-supplied command id, never an ObjectId -- SK0007 fails the build on a member
/// typed MongoDB.Bson.ObjectId, and identity here genuinely belongs to the caller. That also makes
/// _id's own implicit uniqueness the duplicate arbiter, so no separate unique index is needed for
/// correctness; the initializer's index is on entityId, for reads.
/// </remarks>
public sealed class CommandDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    [BsonElement("entityId")]
    public string EntityId { get; set; } = string.Empty;

    [BsonElement("eventType")]
    public string EventType { get; set; } = string.Empty;

    [BsonElement("fingerprint")]
    public string Fingerprint { get; set; } = string.Empty;

    [BsonElement("preDispatchSeq")]
    public long PreDispatchSeq { get; set; }

    [BsonElement("status")]
    public string Status { get; set; } = string.Empty;

    [BsonElement("detail")]
    public string? Detail { get; set; }

    [BsonElement("createdUtc")]
    public DateTime CreatedUtc { get; set; }

    [BsonElement("resolvedUtc")]
    public DateTime? ResolvedUtc { get; set; }
}
```

- [ ] **Step 3: Write the schema initializer**

Create `service/src/Shokunin.Modules.Entities.Persistence.Mongo/MongoCommandsSchemaInitializer.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Entities.Persistence.Mongo;

/// <summary>
/// Ensures the commands collection's indexes. Mongo has no tables to create -- collections appear on
/// first write -- so index creation is the whole of "make the store ready" here (ADR-0029).
/// </summary>
/// <remarks>
/// Unlike the definitions collection, the uniqueness this design depends on is _id's own: the command
/// id IS the document key, so a duplicate insert is rejected without any declared index. This index is
/// on entityId, matching ix_commands_entity_id on the Postgres side, so both providers answer "what
/// was sent to this entity" the same way rather than one of them scanning.
///
/// No distributed lock, deliberately: createIndexes is idempotent and serialized server-side.
/// </remarks>
public sealed class MongoCommandsSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public Task Initialize(CancellationToken ct) =>
        database.GetCollection<CommandDocument>("commands").Indexes.CreateOneAsync(
            new CreateIndexModel<CommandDocument>(
                Builders<CommandDocument>.IndexKeys.Ascending(d => d.EntityId),
                new CreateIndexOptions { Name = "ix_commands_entity_id" }),
            cancellationToken: ct);
}
```

- [ ] **Step 4: Write the store**

Create `service/src/Shokunin.Modules.Entities.Persistence.Mongo/MongoCommandStore.cs`:

```csharp
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Persistence.Mongo;

/// <summary>
/// The Mongo half of the commands table, behaviorally identical to PgCommandStore and proven so by the
/// shared CommandStoreContractTests suite.
/// </summary>
/// <remarks>Public rather than internal: the contract-test subclass constructs this type directly from
/// a separate test assembly, without going through DI.</remarks>
public sealed class MongoCommandStore : ICommandStore
{
    private const int DuplicateKey = 11000;

    private readonly IMongoCollection<CommandDocument> _collection;

    public MongoCommandStore(IMongoDatabase database) =>
        _collection = database.GetCollection<CommandDocument>("commands");

    public async Task<CommandRecord?> Read(string commandId, CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(
            Builders<CommandDocument>.Filter.Eq(d => d.Id, commandId), cancellationToken: ct);
        var document = await cursor.FirstOrDefaultAsync(ct);

        return document is null ? null : ToRecord(document);
    }

    public async Task<Result<Unit>> Create(CommandRecord record, CancellationToken ct)
    {
        var document = new CommandDocument
        {
            Id = record.CommandId,
            EntityId = record.EntityId,
            EventType = record.EventType,
            Fingerprint = record.Fingerprint,
            PreDispatchSeq = record.PreDispatchSeq,
            Status = record.Status.ToString(),
            Detail = record.Detail,
            CreatedUtc = record.CreatedUtc,
            ResolvedUtc = record.ResolvedUtc,
        };

        try
        {
            await _collection.InsertOneAsync(document, cancellationToken: ct);
            return Unit.Value;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            return Error.Conflict($"command {record.CommandId} already exists");
        }
    }

    public async Task<Result<Unit>> Resolve(
        string commandId, CommandStatus status, string? detail, DateTime resolvedUtc, CancellationToken ct)
    {
        var result = await _collection.UpdateOneAsync(
            Builders<CommandDocument>.Filter.Eq(d => d.Id, commandId),
            Builders<CommandDocument>.Update
                .Set(d => d.Status, status.ToString())
                .Set(d => d.Detail, detail)
                .Set(d => d.ResolvedUtc, resolvedUtc),
            cancellationToken: ct);

        // MatchedCount, not ModifiedCount: resolving to the status a row already carries modifies
        // nothing and must still succeed, or a retried resolve turns into a spurious NotFound.
        return result.MatchedCount == 0
            ? Error.NotFound($"command {commandId} not found")
            : Unit.Value;
    }

    /// <summary>A duplicate-key rejection is server error 11000, surfaced as MongoWriteException on a
    /// single insert and MongoBulkWriteException when batched. Both are matched, for the reason
    /// MongoDuplicateKeyClassifier states: a store that only handles the single-insert shape silently
    /// stops classifying the moment a caller batches.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex switch
    {
        MongoWriteException write => write.WriteError?.Code == DuplicateKey,
        MongoBulkWriteException bulk => bulk.WriteErrors.Any(e => e.Code == DuplicateKey),
        _ => false,
    };

    private static CommandRecord ToRecord(CommandDocument d) => new(
        d.Id,
        d.EntityId,
        d.EventType,
        d.Fingerprint,
        d.PreDispatchSeq,
        Enum.Parse<CommandStatus>(d.Status),
        d.Detail,
        DateTime.SpecifyKind(d.CreatedUtc, DateTimeKind.Utc),
        d.ResolvedUtc is { } resolved ? DateTime.SpecifyKind(resolved, DateTimeKind.Utc) : null);
}
```

- [ ] **Step 5: Write the registration**

Create `service/src/Shokunin.Modules.Entities.Persistence.Mongo/EntitiesMongoRegistration.cs`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Entities.Persistence.Mongo;

/// <summary>
/// The Mongo half of the Entities module's store split (ADR-0021): registers the store against the
/// shared IMongoDatabase the Mongo adapter already registered -- this method registers only the store
/// and its schema initializer, never the shared resource itself.
/// </summary>
public static class EntitiesMongoRegistration
{
    public static IServiceCollection AddEntitiesMongoPersistence(this IServiceCollection services)
    {
        services.AddSingleton<ICommandStore, MongoCommandStore>();

        services.AddScoped<ISchemaInitializer>(sp =>
            new MongoCommandsSchemaInitializer(sp.GetRequiredService<IMongoDatabase>()));

        return services;
    }
}
```

- [ ] **Step 6: Build and verify**

- Run: `dotnet build Shokunin.sln -maxcpucount:1`
- Expected: SUCCESS, with no `SK0008` violation — `Shokunin.Modules.Entities.Persistence.Mongo` is internal to the Entities module (module identity is the FIRST segment after `Shokunin.Modules.`), so referencing its own module's port is not a cross-module reach.

- [ ] **Step 7: Commit**

```bash
git add service/src/Shokunin.Modules.Entities.Persistence.Mongo Shokunin.sln
git commit -m "feat(entities): add the Mongo command store"
```

---

## Task 7: One contract, both providers

**Files:**
- Create: `service/tests/Shokunin.IntegrationTests/CommandStoreContractTests.cs`
- Create: `service/tests/Shokunin.IntegrationTests/PostgresCommandStoreTests.cs`
- Create: `service/tests/Shokunin.IntegrationTests/MongoCommandStoreTests.cs`
- Modify: `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`

**Interfaces:**
- Consumes: `ICommandStore`, `CommandRecord`, `CommandStatus` (Task 4); `PgCommandStore` + `CommandsDbContext` + `CommandsSchema` (Task 5); `MongoCommandStore` + `MongoCommandsSchemaInitializer` (Task 6); the existing `TriagePostgresFixture` and `TriageMongoFixture`.
- Produces: nothing consumed later.

- [ ] **Step 1: Write the shared suite**

Create `service/tests/Shokunin.IntegrationTests/CommandStoreContractTests.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The behavior every ICommandStore implementation must satisfy (ADR-0021's "one shared store contract
/// test... run against real servers"). Each subclass supplies a store bound to its own real backend;
/// the facts below are identical for both, which is the whole point.
/// </summary>
/// <remarks>NewStore() must return a store over a FRESH, EMPTY commands table on every call.</remarks>
public abstract class CommandStoreContractTests
{
    protected abstract ICommandStore NewStore();

    private static readonly DateTime Created = new(2026, 8, 25, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Resolved = new(2026, 8, 25, 12, 0, 5, DateTimeKind.Utc);

    private static CommandRecord Pending(string commandId = "cmd-1", string entityId = "E1") => new(
        commandId, entityId, "prd.approved", "fingerprint-a", PreDispatchSeq: 3,
        CommandStatus.Pending, Detail: null, Created, ResolvedUtc: null);

    [Fact]
    public async Task Read_of_an_unsubmitted_id_is_null() =>
        (await NewStore().Read("never-sent", CancellationToken.None)).Should().BeNull();

    [Fact]
    public async Task A_created_command_reads_back_field_for_field()
    {
        var store = NewStore();

        (await store.Create(Pending(), CancellationToken.None)).IsSuccess.Should().BeTrue();

        var read = await store.Read("cmd-1", CancellationToken.None);
        read.Should().NotBeNull();
        read!.CommandId.Should().Be("cmd-1");
        read.EntityId.Should().Be("E1");
        read.EventType.Should().Be("prd.approved");
        read.Fingerprint.Should().Be("fingerprint-a");
        read.PreDispatchSeq.Should().Be(3);
        read.Status.Should().Be(CommandStatus.Pending);
        read.Detail.Should().BeNull();
        read.CreatedUtc.Should().Be(Created);
        read.CreatedUtc.Kind.Should().Be(DateTimeKind.Utc, "a stored timestamp that reads back as Unspecified silently shifts by the server's offset");
        read.ResolvedUtc.Should().BeNull();
    }

    /// <summary>The idempotency arbiter itself. Two concurrent first-uses of one command id must not
    /// both land; the loser re-reads and takes the replay path, which is only possible if this is a
    /// modeled Conflict rather than an overwrite or an exception.</summary>
    [Fact]
    public async Task A_duplicate_command_id_is_a_Conflict_and_does_not_overwrite()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);

        var second = await store.Create(
            Pending() with { Fingerprint = "fingerprint-b", EventType = "something.else" },
            CancellationToken.None);

        second.IsSuccess.Should().BeFalse();
        second.Error!.Kind.Should().Be(ErrorKind.Conflict);

        var read = await store.Read("cmd-1", CancellationToken.None);
        read!.Fingerprint.Should().Be("fingerprint-a", "the first submission's row must survive intact");
        read.EventType.Should().Be("prd.approved");
    }

    [Fact]
    public async Task Resolve_moves_the_row_to_its_terminal_status()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);

        var resolved = await store.Resolve(
            "cmd-1", CommandStatus.Applied, detail: null, Resolved, CancellationToken.None);

        resolved.IsSuccess.Should().BeTrue();
        var read = await store.Read("cmd-1", CancellationToken.None);
        read!.Status.Should().Be(CommandStatus.Applied);
        read.ResolvedUtc.Should().Be(Resolved);
        read.ResolvedUtc!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public async Task Resolve_carries_a_detail_message()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);

        await store.Resolve("cmd-1", CommandStatus.Error, "the entity moved", Resolved, CancellationToken.None);

        (await store.Read("cmd-1", CancellationToken.None))!.Detail.Should().Be("the entity moved");
    }

    [Fact]
    public async Task Resolve_is_idempotent()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);
        await store.Resolve("cmd-1", CommandStatus.Applied, null, Resolved, CancellationToken.None);

        var again = await store.Resolve("cmd-1", CommandStatus.Applied, null, Resolved, CancellationToken.None);

        again.IsSuccess.Should().BeTrue("a retried resolve must not become a spurious NotFound");
    }

    [Fact]
    public async Task Resolve_of_an_unknown_id_is_NotFound()
    {
        var result = await NewStore().Resolve(
            "never-sent", CommandStatus.Applied, null, Resolved, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task Every_status_round_trips_by_name()
    {
        // Stored as names, not ordinals. If either store ever writes an ordinal, reordering the enum
        // silently reinterprets every stored row, and this fact is what makes that impossible to ship.
        foreach (var status in Enum.GetValues<CommandStatus>())
        {
            var store = NewStore();
            await store.Create(Pending(), CancellationToken.None);
            await store.Resolve("cmd-1", status, null, Resolved, CancellationToken.None);

            (await store.Read("cmd-1", CancellationToken.None))!.Status.Should().Be(status);
        }
    }

    [Fact]
    public async Task Commands_are_addressed_globally_rather_than_per_entity()
    {
        // The command id is the primary key on its own, because /v1/commands/{id} addresses one thing.
        // Reusing an id under a different entity must therefore still collide.
        var store = NewStore();
        await store.Create(Pending(commandId: "shared", entityId: "E1"), CancellationToken.None);

        var second = await store.Create(
            Pending(commandId: "shared", entityId: "E2"), CancellationToken.None);

        second.Error!.Kind.Should().Be(ErrorKind.Conflict);
    }
}
```

- [ ] **Step 2: Write the Postgres subclass**

Create `service/tests/Shokunin.IntegrationTests/PostgresCommandStoreTests.cs`, mirroring `PostgresDefinitionStoreTests`:

```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared CommandStoreContractTests suite against PgCommandStore on a real Postgres
/// container. Each NewStore() truncates the table on the class-shared container, so the facts never
/// see another fact's rows.</summary>
/// <remarks>Every context this class opens is owned by the class and disposed with it, matching
/// PostgresDefinitionStoreTests: xUnit builds a new instance per fact, so that is the tightest
/// lifetime available.</remarks>
public class PostgresCommandStoreTests : CommandStoreContractTests, IClassFixture<TriagePostgresFixture>, IDisposable
{
    private readonly TriagePostgresFixture _pg;
    private readonly List<CommandsDbContext> _contexts = new();

    public PostgresCommandStoreTests(TriagePostgresFixture pg) => _pg = pg;

    public void Dispose()
    {
        foreach (var context in _contexts)
        {
            context.Dispose();
        }

        _contexts.Clear();
        GC.SuppressFinalize(this);
    }

    protected override ICommandStore NewStore()
    {
        var db = NewContext();
        // Concatenated rather than interpolated: ProbeTable is a const, so this folds to a literal and
        // no EF raw-SQL analyzer has an interpolation to complain about.
        db.Database.ExecuteSqlRaw("TRUNCATE TABLE " + CommandsSchema.ProbeTable);
        return new PgCommandStore(db);
    }

    private CommandsDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<CommandsDbContext>()
            .UseNpgsql(_pg.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(CommandsSchema.MigrationsAssembly);
                npgsql.MigrationsHistoryTable(CommandsSchema.HistoryTable);
            })
            .Options;
        var db = new CommandsDbContext(options);
        _contexts.Add(db);
        new EfSchemaInitializer<CommandsDbContext>(db, CommandsSchema.ProbeTable)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return db;
    }
}
```

- [ ] **Step 3: Write the Mongo subclass**

Create `service/tests/Shokunin.IntegrationTests/MongoCommandStoreTests.cs`:

```csharp
using System;
using System.Threading;
using MongoDB.Driver;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.Mongo;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared CommandStoreContractTests suite against MongoCommandStore on a real
/// ephemeral mongod. Each NewStore() gets a uniquely-named database, and the schema initializer runs
/// on every one so the collection is indexed the way a real host would have it.</summary>
public class MongoCommandStoreTests : CommandStoreContractTests, IClassFixture<TriageMongoFixture>
{
    private readonly TriageMongoFixture _mongo;

    public MongoCommandStoreTests(TriageMongoFixture mongo) => _mongo = mongo;

    protected override ICommandStore NewStore()
    {
        var database = new MongoClient(_mongo.ConnectionString)
            .GetDatabase($"shokunin_commands_{Guid.NewGuid():N}");
        new MongoCommandsSchemaInitializer(database).Initialize(CancellationToken.None)
            .GetAwaiter().GetResult();
        return new MongoCommandStore(database);
    }
}
```

- [ ] **Step 4: Add the Mongo project reference**

In `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`, beside the Postgres reference added in Task 5:

```xml
    <ProjectReference Include="..\..\src\Shokunin.Modules.Entities.Persistence.Mongo\Shokunin.Modules.Entities.Persistence.Mongo.csproj" />
```

- [ ] **Step 5: Run both suites and verify they pass**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter "FullyQualifiedName~CommandStoreTests" -maxcpucount:1`
- Expected: PASS on both subclasses, every fact. A fact that passes on one provider and fails on the other is the exact divergence this suite exists to catch — fix the store, never the fact.

- [ ] **Step 6: Commit**

```bash
git add service/tests/Shokunin.IntegrationTests
git commit -m "test(entities): prove both command stores against one contract"
```

---

## Task 8: The intake decision tree

**Files:**
- Create: `service/src/Shokunin.Modules.Entities/Domain/CommandSubmitter.cs`
- Create: `service/src/Shokunin.Modules.Entities/Domain/CommandReader.cs`
- Modify: `service/src/Shokunin.Statecharts/Durable/ActivityConventions.cs` (engine — add the reserved prefix)
- Modify: `service/src/Shokunin.Modules.Entities/EntitiesModule.cs`

**Interfaces:**
- Consumes: `ICommandStore`, `CommandRecord`, `CommandStatus`, `CommandFingerprint`, `CommandId`, `EntityId` (Tasks 3-4); `IEntityStore`, `IStatechartDispatcher`, `DispatchOutcome`, `StateEvent` (Task 1); `ICurrentUser`, `Result`, `Error`.
- Produces:
  - `public sealed record SubmitCommandCommand(string? CommandId, string EntityId, string? EventType, JObject? Payload)`
  - `public sealed class CommandSubmitter` with `Task<Result<CommandRecord>> Submit(SubmitCommandCommand command, CancellationToken ct)`
  - `public sealed class CommandReader` with `Task<Result<CommandRecord>> Get(string commandId, CancellationToken ct)`
  - `ActivityConventions.ReservedEventPrefix` (const string `"activity."`)

- [ ] **Step 1: Add the reserved prefix to the engine's conventions**

Modify `engine/src/Shokunin.Statecharts/Durable/ActivityConventions.cs`. Add beside `FailedEvent`:

```csharp
    /// <summary>The namespace reserved for the activity spine's own events. HTTP intake rejects any
    /// event type starting with this, because a caller able to post one could complete an activity
    /// that never ran or forge the terminal failure mark. Matched as a PREFIX rather than against a
    /// list of known names, so a reserved event added later is covered without a second edit.</summary>
    public const string ReservedEventPrefix = "activity.";
```

Confirm `FailedEvent` still starts with it — `"activity.failed"` does, and that consistency is the point.

- [ ] **Step 2: Write the submitter**

Create `service/src/Shokunin.Modules.Entities/Domain/CommandSubmitter.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Entities.Domain;

public sealed record SubmitCommandCommand(string? CommandId, string EntityId, string? EventType, JObject? Payload);

/// <summary>
/// HTTP command intake: record the submission durably, dispatch it inline, and resolve the row to a
/// terminal status. The commands table is a receipt, not a queue -- there is no background worker,
/// because StatechartDispatcher.Dispatch already runs the transition to completion under the
/// per-entity lock and only the activity it launches is asynchronous.
/// </summary>
/// <remarks>
/// Every expected failure is a modeled Error, never an exception reaching transport, matching
/// EntityCreator. Recovery of a Pending row is client-driven and guarded by the entity's Seq: see
/// Resume below for why a moved entity resolves to Error rather than re-dispatching.
/// </remarks>
public sealed class CommandSubmitter(
    ICommandStore commands,
    IEntityStore entities,
    IStatechartDispatcher dispatcher,
    ICurrentUser currentUser,
    Func<DateTimeOffset> clock)
{
    public async Task<Result<CommandRecord>> Submit(SubmitCommandCommand command, CancellationToken ct)
    {
        var commandId = CommandId.Validate(command.CommandId);
        if (!commandId.IsSuccess) return commandId.Error!;

        var entityId = EntityId.Validate(command.EntityId);
        if (!entityId.IsSuccess) return entityId.Error!;

        if (string.IsNullOrWhiteSpace(command.EventType))
            return Error.Validation("An event type is required.");

        // A caller able to post activity.succeeded could complete an activity that never ran; one able
        // to post activity.failed could forge the terminal failure mark ApplyTransitionStep writes.
        // The activity spine keeps its in-process door, which is the only caller with any business
        // using these types.
        if (command.EventType.StartsWith(ActivityConventions.ReservedEventPrefix, StringComparison.Ordinal))
            return Error.Validation(
                $"Event types starting with '{ActivityConventions.ReservedEventPrefix}' are reserved for the activity runtime.");

        var fingerprint = CommandFingerprint.Of(entityId.Value!, command.EventType, command.Payload);

        var existing = await commands.Read(commandId.Value!, ct);
        if (existing is not null)
        {
            return existing.Fingerprint != fingerprint
                ? Error.Conflict(
                    $"Command '{commandId.Value}' was already submitted with different content. "
                    + "An idempotency key may not be reused for different work.")
                : existing.Status == CommandStatus.Pending
                    ? await Resume(existing, command, ct)
                    : existing;   // a true replay of a settled command: return the stored outcome
        }

        // The entity must exist before anything durable is written: a command against a nonexistent
        // entity is a bad request, not a receipt worth keeping.
        var entity = entities.Load(entityId.Value!);
        if (entity is null)
            return Error.NotFound($"Entity '{entityId.Value}' was not found.");

        var record = new CommandRecord(
            commandId.Value!, entityId.Value!, command.EventType, fingerprint,
            entity.Seq, CommandStatus.Pending, Detail: null, clock().UtcDateTime, ResolvedUtc: null);

        var created = await commands.Create(record, ct);
        if (!created.IsSuccess)
        {
            // Lost a race with another first-use of this id. The winner's row is the truth, so re-read
            // and take the replay path rather than reporting a conflict the caller cannot act on.
            var winner = await commands.Read(commandId.Value!, ct);
            if (winner is null)
                return Error.Unexpected(
                    "command_vanished_after_conflict",
                    $"Command '{commandId.Value}' was rejected as a duplicate but could not be read back.");

            return winner.Fingerprint == fingerprint
                ? winner
                : Error.Conflict(
                    $"Command '{commandId.Value}' was already submitted with different content.");
        }

        return await DispatchAndResolve(record, command.Payload, ct);
    }

    /// <summary>
    /// Recovery of a row left Pending -- by a crash, a cancelled connection, or, far more commonly, an
    /// exception out of Dispatch (a lock-acquisition timeout under contention).
    /// </summary>
    /// <remarks>
    /// If the entity's Seq still matches what was recorded before dispatch, nothing committed, so
    /// nothing can be double-applied and a re-dispatch is safe. If it has advanced, the outcome is
    /// genuinely unknowable: the earlier dispatch may have committed and then failed to update the
    /// row. Re-applying would risk double-firing a state event, so the row is resolved to Error with
    /// an explicit message instead. This can under-report -- an unrelated concurrent event moves the
    /// entity while ours never ran -- and that is the deliberate trade: under-reporting is recoverable
    /// by a caller, double-firing is not.
    /// </remarks>
    private async Task<Result<CommandRecord>> Resume(
        CommandRecord pending, SubmitCommandCommand command, CancellationToken ct)
    {
        var entity = entities.Load(pending.EntityId);
        if (entity is null)
            return Error.NotFound($"Entity '{pending.EntityId}' was not found.");

        if (entity.Seq != pending.PreDispatchSeq)
        {
            return await Resolve(
                pending,
                CommandStatus.Error,
                $"The outcome of this command is indeterminate: entity '{pending.EntityId}' advanced from "
                + $"seq {pending.PreDispatchSeq} to {entity.Seq} while the command was pending, so it was "
                + "not re-applied.",
                ct);
        }

        return await DispatchAndResolve(pending, command.Payload, ct);
    }

    private async Task<Result<CommandRecord>> DispatchAndResolve(
        CommandRecord record, JObject? payload, CancellationToken ct)
    {
        DispatchOutcome outcome;
        try
        {
            outcome = await dispatcher.Dispatch(
                record.EntityId,
                new StateEvent(record.EventType, payload, currentUser.Actor));
        }
        catch (Exception)
        {
            // The row stays Pending and the caller still gets its 202. A lock-acquisition timeout under
            // contention lands here, and the client's retry with the same command id finds the entity
            // unmoved and re-dispatches. Not rethrown: the submission IS recorded, which is exactly
            // what 202 claims, and a 500 would tell the caller nothing was accepted when something was.
            return record;
        }

        return await Resolve(record, StatusFor(outcome), DetailFor(outcome), ct);
    }

    private async Task<Result<CommandRecord>> Resolve(
        CommandRecord record, CommandStatus status, string? detail, CancellationToken ct)
    {
        var resolvedUtc = clock().UtcDateTime;
        var resolved = await commands.Resolve(record.CommandId, status, detail, resolvedUtc, ct);
        if (!resolved.IsSuccess) return resolved.Error!;

        return record with { Status = status, Detail = detail, ResolvedUtc = resolvedUtc };
    }

    /// <summary>
    /// The dispatch verdict as a client-visible status. Failed maps to Applied because the
    /// activity-failed mark DID write a seq-fenced entity change and a transition record; it is not a
    /// separate client-facing status, and adding one would expand a frozen vocabulary. A client cannot
    /// reach it anyway, since the reserved-prefix guard rejects the event types that produce it.
    /// </summary>
    private static CommandStatus StatusFor(DispatchOutcome outcome) => outcome switch
    {
        DispatchOutcome.Transitioned => CommandStatus.Applied,
        DispatchOutcome.Failed => CommandStatus.Applied,
        DispatchOutcome.DroppedUnhandled => CommandStatus.DroppedUnhandled,
        DispatchOutcome.DroppedStale => CommandStatus.DroppedStale,
        _ => CommandStatus.Error,
    };

    private static string? DetailFor(DispatchOutcome outcome) => outcome switch
    {
        DispatchOutcome.DroppedUnhandled =>
            "No transition matched this event in the entity's current state; the entity was not advanced.",
        DispatchOutcome.DroppedStale =>
            "The entity had already moved past the point this event was armed against.",
        DispatchOutcome.Error =>
            "The transition failed and the entity was not advanced by this event.",
        _ => null,
    };
}
```

- [ ] **Step 3: Write the reader**

Create `service/src/Shokunin.Modules.Entities/Domain/CommandReader.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>The point read behind GET /v1/commands/{id}, with not-found modeled as an Error.</summary>
public sealed class CommandReader(ICommandStore commands)
{
    public async Task<Result<CommandRecord>> Get(string commandId, CancellationToken ct) =>
        await commands.Read(commandId, ct) is { } record
            ? record
            : Error.NotFound($"Command '{commandId}' was not found.");
}
```

- [ ] **Step 4: Register both services**

Modify `service/src/Shokunin.Modules.Entities/EntitiesModule.cs`. Inside `Register`, beside the existing two:

```csharp
        services.AddScoped<CommandSubmitter>();
        services.AddScoped<CommandReader>();
```

- [ ] **Step 5: Build**

- Run: `dotnet build Shokunin.sln -maxcpucount:1`
- Expected: SUCCESS. Behavior is proven by Task 10's facts against a real host — this task's deliverable is the decision tree compiling against real ports, and Task 10 is where a reviewer can reject it on behavior.

- [ ] **Step 6: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Durable/ActivityConventions.cs service/src/Shokunin.Modules.Entities
git commit -m "feat(entities): add command intake and its pending-row recovery"
```

---

## Task 9: The two endpoints

**Files:**
- Create: `service/src/Shokunin.Modules.Entities/Transport/CommandContracts.cs`
- Create: `service/src/Shokunin.Modules.Entities/Transport/SubmitCommandEndpoint.cs`
- Create: `service/src/Shokunin.Modules.Entities/Transport/GetCommandEndpoint.cs`
- Modify: `service/src/Shokunin.Host/HostComposition.cs`

**Interfaces:**
- Consumes: `CommandSubmitter`, `CommandReader`, `CommandRecord`, `SubmitCommandCommand` (Task 8); `ResultEndpoint`'s four-argument overload (Task 2); `AddEntitiesPostgresPersistence` (Task 5), `AddEntitiesMongoPersistence` (Task 6).
- Produces: `POST /v1/entities/{id}/commands` and `GET /v1/commands/{id}`.

- [ ] **Step 1: Write the contracts**

Create `service/src/Shokunin.Modules.Entities/Transport/CommandContracts.cs`:

```csharp
using System;
using System.Text.Json;
using Shokunin.Modules.Entities.Domain;

namespace Shokunin.Modules.Entities.Transport;

public sealed class SubmitCommandRequest
{
    /// <summary>The entity, from the route.</summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// The caller's idempotency key, and the id of the command resource this creates. Required: a
    /// server-minted fallback would make the idempotency optional in practice, which defeats it.
    /// </summary>
    public string CommandId { get; set; } = "";

    /// <summary>The statechart event to apply, for example "prd.approved".</summary>
    public string Event { get; set; } = "";

    public JsonElement? Payload { get; set; }
}

public sealed class GetCommandRequest
{
    public string Id { get; set; } = "";
}

/// <summary>
/// The command resource. It deliberately carries neither the fingerprint nor preDispatchSeq: both are
/// internal arbitration state, and exposing the fingerprint would invite clients to compute it
/// themselves and depend on its algorithm.
/// </summary>
public sealed class CommandResponse
{
    public string CommandId { get; set; } = "";
    public string EntityId { get; set; } = "";
    public string Event { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Detail { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? ResolvedUtc { get; set; }

    public static CommandResponse From(CommandRecord r) => new()
    {
        CommandId = r.CommandId,
        EntityId = r.EntityId,
        Event = r.EventType,
        Status = WireStatus(r.Status),
        Detail = r.Detail,
        CreatedUtc = r.CreatedUtc,
        ResolvedUtc = r.ResolvedUtc,
    };

    /// <summary>The wire vocabulary is snake_case and frozen (ROADMAP, Slice 3): pending, applied,
    /// dropped_unhandled, dropped_stale, error. Mapped explicitly rather than by ToString(), so
    /// renaming the enum cannot silently change the public contract.</summary>
    private static string WireStatus(CommandStatus status) => status switch
    {
        CommandStatus.Pending => "pending",
        CommandStatus.Applied => "applied",
        CommandStatus.DroppedUnhandled => "dropped_unhandled",
        CommandStatus.DroppedStale => "dropped_stale",
        _ => "error",
    };
}
```

- [ ] **Step 2: Write the submit endpoint**

Create `service/src/Shokunin.Modules.Entities/Transport/SubmitCommandEndpoint.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

/// <summary>
/// HTTP command intake. Answers 202 rather than 201 because the submission is recorded and its
/// consequences are still unfolding: a committed transition may have launched an activity or armed a
/// deadline that are both still in flight when this returns.
/// </summary>
internal sealed class SubmitCommandEndpoint(CommandSubmitter submitter)
    : ResultEndpoint<SubmitCommandRequest, CommandResponse>
{
    public override void Configure()
    {
        Post("/v1/entities/{id}/commands");
        AllowAnonymous();
    }

    public override async Task HandleAsync(SubmitCommandRequest req, CancellationToken ct)
    {
        var payload = req.Payload is { } p ? JObject.Parse(p.GetRawText()) : null;
        var command = new SubmitCommandCommand(req.CommandId, req.Id, req.Event, payload);

        await SendResultAsync(
            await submitter.Submit(command, ct),
            CommandResponse.From,
            c => $"/v1/commands/{c.CommandId}",
            202,
            ct);
    }
}
```

- [ ] **Step 3: Write the read endpoint**

Create `service/src/Shokunin.Modules.Entities/Transport/GetCommandEndpoint.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

internal sealed class GetCommandEndpoint(CommandReader reader)
    : ResultEndpoint<GetCommandRequest, CommandResponse>
{
    public override void Configure()
    {
        Get("/v1/commands/{id}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(GetCommandRequest req, CancellationToken ct) =>
        await SendResultAsync(await reader.Get(req.Id, ct), CommandResponse.From, ct);
}
```

- [ ] **Step 4: Wire both persistence halves into the host**

Modify `service/src/Shokunin.Host/HostComposition.cs`. Add the two `using` directives beside the existing Definitions ones:

```csharp
using Shokunin.Modules.Entities.Persistence.Mongo;
using Shokunin.Modules.Entities.Persistence.Postgres;
```

In `AddPersistence`, on the Postgres branch, after `AddDefinitionsPostgresPersistence`:

```csharp
            services.AddEntitiesPostgresPersistence(selection.ConnectionString);
```

On the Mongo branch, after `AddDefinitionsMongoPersistence`:

```csharp
        services.AddEntitiesMongoPersistence();
```

Add both project references to `service/src/Shokunin.Host/Shokunin.Host.csproj`, beside the existing Definitions persistence references:

```xml
    <ProjectReference Include="..\Shokunin.Modules.Entities.Persistence.Postgres\Shokunin.Modules.Entities.Persistence.Postgres.csproj" />
    <ProjectReference Include="..\Shokunin.Modules.Entities.Persistence.Mongo\Shokunin.Modules.Entities.Persistence.Mongo.csproj" />
```

- [ ] **Step 5: Build and verify the analyzers are satisfied**

- Run: `dotnet build Shokunin.sln -maxcpucount:1`
- Expected: SUCCESS with no `SK0001` (both endpoints derive from `ResultEndpoint`), no `SK0003` (both routes are versioned string literals), no `SK0004`, and no `SK0008`.

- [ ] **Step 6: Commit**

```bash
git add service/src/Shokunin.Modules.Entities/Transport service/src/Shokunin.Host
git commit -m "feat(entities): expose command intake and command reads over HTTP"
```

---

## Task 10: The end-to-end proof, on both providers

**Files:**
- Create: `service/tests/Shokunin.IntegrationTests/CommandIntakeTests.cs`

**Interfaces:**
- Consumes: everything above; the existing `SkeletonAppFactory` (Postgres, boots `Program`) and `MongoAppFactory` (Mongo, boots `HostComposition` directly); the fixture and stub-publishing pattern in `StatechartWalkTests`.
- Produces: nothing consumed later.

- [ ] **Step 1: Write the failing facts**

Create `service/tests/Shokunin.IntegrationTests/CommandIntakeTests.cs`. Mirror `StatechartWalkTests`' shape exactly: an abstract base with `NewHost()`, then a Postgres subclass over `SkeletonAppFactory` and a Mongo subclass over `MongoAppFactory`.

Reuse `StatechartWalkTests`' fixture-publishing helper rather than re-inventing one: the same `fixtures/feature.statechart.json`, the same stub activity registration for `build-wf` / `test-wf` / `deploy-wf`. Extract that helper into a shared internal static class if it is currently private, rather than copying it — a second copy drifts from the fixture.

```csharp
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The end-to-end proof for command intake, on both persistence providers. Slice 2's finding was that
/// Postgres-only coverage hid a total Mongo failure for the entire life of a subsystem; a
/// Postgres-only suite here would be the same mistake with the same excuse.
/// </summary>
/// <remarks>
/// Every fact in a subclass shares one host and one database, so each uses a distinct entity id and a
/// distinct command id. No fact here polls: Dispatch runs the transition synchronously under the
/// entity lock, so by the time the POST returns, the row has been resolved.
/// </remarks>
public abstract class CommandIntakeTests
{
    protected abstract Task<(HttpClient Client, IServiceProvider Services)> NewHost();

    private static async Task CreateEntity(HttpClient client, string id, string riskLevel = "low")
    {
        var created = await client.PostAsJsonAsync("/v1/entities", new
        {
            id,
            definitionId = "feature-statechart",
            data = new { title = "intake", riskLevel }
        });
        created.IsSuccessStatusCode.Should().BeTrue();
    }

    private static Task<HttpResponseMessage> Submit(
        HttpClient client, string entityId, string commandId, string @event, object? payload = null) =>
        client.PostAsJsonAsync($"/v1/entities/{entityId}/commands", new { commandId, @event, payload });

    [Fact]
    public async Task An_applied_command_advances_the_entity_and_reports_applied()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-APPLY");

        var response = await Submit(client, "CMD-APPLY", "cmd-apply-1", "prd.approved");

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        response.Headers.Location!.ToString().Should().Be("/v1/commands/cmd-apply-1");

        var command = await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-apply-1");
        command.GetProperty("status").GetString().Should().Be("applied");
        command.GetProperty("entityId").GetString().Should().Be("CMD-APPLY");
        command.GetProperty("event").GetString().Should().Be("prd.approved");

        var entity = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-APPLY");
        entity.GetProperty("state").GetString().Should().Be("build");
    }

    /// <summary>
    /// The idempotency proof, asserted on the TRANSITION LOG rather than on two 202s. Two identical
    /// POSTs both answering 202 is satisfied equally well by a replay short-circuit that does not exist
    /// and an event applied twice; only the transition count can tell those apart, which is the whole
    /// lesson Slice 2 recorded about walks that cannot fail.
    /// </summary>
    [Fact]
    public async Task A_replayed_command_is_applied_exactly_once()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-REPLAY");

        var first = await Submit(client, "CMD-REPLAY", "cmd-replay-1", "prd.approved");
        var second = await Submit(client, "CMD-REPLAY", "cmd-replay-1", "prd.approved");

        first.StatusCode.Should().Be(HttpStatusCode.Accepted);
        second.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-REPLAY/transitions");
        transitions.GetArrayLength().Should().Be(
            1, "a replayed command id must not dispatch a second time");
    }

    [Fact]
    public async Task Reusing_a_command_id_for_different_content_is_a_conflict()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-REUSE");

        await Submit(client, "CMD-REUSE", "cmd-reuse-1", "prd.approved");
        var reused = await Submit(client, "CMD-REUSE", "cmd-reuse-1", "something.else");

        reused.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task An_unhandled_event_is_recorded_rather_than_silently_dropped()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-UNHANDLED");

        var response = await Submit(client, "CMD-UNHANDLED", "cmd-unhandled-1", "totally.unhandled");

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var command = await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-unhandled-1");
        command.GetProperty("status").GetString().Should().Be("dropped_unhandled");
        command.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-UNHANDLED/transitions");
        transitions.GetArrayLength().Should().Be(0, "an unhandled event writes nothing");
    }

    /// <summary>The reserved-prefix guard, asserted on the ENTITY as well as the status code: a 400
    /// that still marked the entity Failed would be worse than no guard, because the caller would
    /// believe nothing happened.</summary>
    [Fact]
    public async Task A_reserved_event_type_is_rejected_and_touches_nothing()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-RESERVED");

        var response = await Submit(client, "CMD-RESERVED", "cmd-reserved-1", ActivityConventions.FailedEvent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var entity = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-RESERVED");
        entity.GetProperty("status").GetString().Should().Be("WaitingOnHuman", "the entity must be untouched");
        entity.GetProperty("seq").GetInt64().Should().Be(0);

        var command = await client.GetAsync("/v1/commands/cmd-reserved-1");
        command.StatusCode.Should().Be(
            HttpStatusCode.NotFound, "a rejected submission must leave no durable receipt");
    }

    [Fact]
    public async Task A_command_against_an_unknown_entity_is_a_404_and_writes_nothing()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);

        var response = await Submit(client, "NO-SUCH-ENTITY", "cmd-ghost-1", "prd.approved");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/v1/commands/cmd-ghost-1")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_unknown_command_id_is_a_404() =>
        (await (await NewHost()).Client.GetAsync("/v1/commands/never-submitted"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

    /// <summary>
    /// The seq guard on pending recovery. The pending row is written directly through ICommandStore --
    /// simulating a process that died between Create and Resolve -- and the entity is then advanced by
    /// an independent dispatch, so a resubmission must resolve the row to error rather than re-apply an
    /// event whose fate is unknowable.
    /// </summary>
    [Fact]
    public async Task A_pending_command_whose_entity_moved_resolves_to_error_without_re_applying()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-STALE");

        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICommandStore>();
        var fingerprint = CommandFingerprint.Of("CMD-STALE", "prd.approved", null);
        await store.Create(
            new CommandRecord(
                "cmd-stale-1", "CMD-STALE", "prd.approved", fingerprint, PreDispatchSeq: 0,
                CommandStatus.Pending, null, DateTime.UtcNow, null),
            default);

        // Move the entity out from under the pending row, in-process.
        var dispatcher = services.GetRequiredService<IStatechartDispatcher>();
        await dispatcher.Dispatch("CMD-STALE", new StateEvent("prd.approved", By: "tester"));

        var resubmitted = await Submit(client, "CMD-STALE", "cmd-stale-1", "prd.approved");

        resubmitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var command = await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-stale-1");
        command.GetProperty("status").GetString().Should().Be("error");
        command.GetProperty("detail").GetString().Should().Contain("indeterminate");

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-STALE/transitions");
        transitions.GetArrayLength().Should().Be(
            1, "the pending command must not have been re-applied on top of the dispatch that moved the entity");
    }

    /// <summary>The other arm of the seq guard: an entity that has NOT moved is safe to re-dispatch,
    /// so a client retry recovers a row a crash left pending.</summary>
    [Fact]
    public async Task A_pending_command_whose_entity_has_not_moved_is_re_dispatched()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-RESUME");

        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICommandStore>();
        var fingerprint = CommandFingerprint.Of("CMD-RESUME", "prd.approved", null);
        await store.Create(
            new CommandRecord(
                "cmd-resume-1", "CMD-RESUME", "prd.approved", fingerprint, PreDispatchSeq: 0,
                CommandStatus.Pending, null, DateTime.UtcNow, null),
            default);

        var resubmitted = await Submit(client, "CMD-RESUME", "cmd-resume-1", "prd.approved");

        resubmitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-resume-1"))
            .GetProperty("status").GetString().Should().Be("applied");
        (await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-RESUME"))
            .GetProperty("state").GetString().Should().Be("build");
    }

    /// <summary>The actor comes from ICurrentUser, never the body, so a caller cannot forge the value
    /// that lands in the audit log. With AllowActorHeader off, the actor is null and the transition
    /// records no attribution -- which is the honest answer, not a bug.</summary>
    [Fact]
    public async Task The_transition_is_attributed_to_the_ambient_caller_not_the_body()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-ACTOR");

        await Submit(client, "CMD-ACTOR", "cmd-actor-1", "prd.approved", new { by = "user:forged" });

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-ACTOR/transitions");
        transitions[0].GetProperty("by").ValueKind.Should().Be(
            JsonValueKind.Null, "an unauthenticated caller is unattributed, and the body cannot claim otherwise");
    }
}

public class PostgresCommandIntakeTests : CommandIntakeTests, IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    protected override Task<(HttpClient, IServiceProvider)> NewHost() =>
        Task.FromResult((_factory.CreateClient(), _factory.Services));
}

public class MongoCommandIntakeTests : CommandIntakeTests, IAsyncLifetime
{
    private readonly MongoAppFactory _factory = new();

    public Task InitializeAsync() => _factory.InitializeAsync();

    public Task DisposeAsync() => _factory.DisposeAsync();

    protected override Task<(HttpClient, IServiceProvider)> NewHost() =>
        Task.FromResult((_factory.CreateClient(), _factory.Services));
}
```

Resolve `PublishFeatureChartAndStubs` by extracting `StatechartWalkTests`' existing private helper into an internal static class both suites call. Do not copy it.

- [ ] **Step 2: Run and verify they fail for the right reason**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~CommandIntakeTests -maxcpucount:1`
- Expected: FAIL. If any fact fails to COMPILE, fix the test. If a fact fails on an assertion, that is a real defect in Tasks 8-9 — fix the implementation, never the assertion.

- [ ] **Step 3: Make them pass**

Fix whatever the failures name. Likely candidates, in order of probability: FastEndpoints not binding the route `{id}` into `SubmitCommandRequest.Id`; the `@event` property name reaching the wire as `event`; `ICommandStore` not resolvable from the scope in the two pending facts because it is registered Scoped on Postgres and Singleton on Mongo (the test resolves through a scope, which works for both).

- [ ] **Step 4: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS, every project.

- [ ] **Step 5: Mutation-check the idempotency fact**

This is not optional, and it is the lesson Slice 2 paid for. Temporarily delete the replay short-circuit in `CommandSubmitter.Submit` — the branch returning `existing` for a settled command — and run:

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~A_replayed_command_is_applied_exactly_once -maxcpucount:1`
- Expected: FAIL on BOTH subclasses, reporting 2 transitions instead of 1.

Then restore the branch and confirm the fact passes again. A fact that survives the deletion proves nothing and must be strengthened before this task is complete.

- [ ] **Step 6: Commit**

```bash
git add service/tests/Shokunin.IntegrationTests
git commit -m "test(entities): prove command intake end to end on both providers"
```

---

## Task 11: Regenerate the client and update the record

**Files:**
- Modify: `tools/codegen/openapi.json`, `clients/typescript/` (generated)
- Modify: `ROADMAP.md`
- Create: `docs/adr/0033-command-intake.md`

**Interfaces:**
- Consumes: the endpoints from Task 9.
- Produces: nothing consumed later.

- [ ] **Step 1: Regenerate the TypeScript client**

The host reads its connection string eagerly before `builder.Build()` and runs every schema initializer before serving, so a live Postgres is required:

```bash
docker compose up -d
bun run codegen
```

Confirm `tools/codegen/openapi.json` now contains both new routes, and that `POST /v1/entities/{id}/commands` documents a `202`.

- [ ] **Step 2: Write the ADR**

Create `docs/adr/0033-command-intake.md`, following the structure of `docs/adr/0032-statechart-runtime-hosting.md`: Context, Decision, Consequences, Open edges, Enforced by. It must record, at minimum:

- Why `Dispatch` now returns a verdict, and why a second method was rejected.
- Why the commands table is a receipt rather than a queue, and why 202 is honest under inline dispatch.
- The fingerprint's canonical-JSON basis and why raw bytes were rejected.
- The seq-guarded pending recovery, both arms, and the deliberate under-reporting trade.
- Why the route is `commands` and not `events`.
- Why reserved event types are rejected at intake.
- Open edges: the untuned 30s + 30s request latency, the under-reporting arm, and the unbounded commands table.
- Enforced by: name every test file and what each one actually proves, in the style ADR-0024 uses.

- [ ] **Step 3: Update the roadmap**

Modify `ROADMAP.md`. Change Slice 3's bullet from a forward-looking description to a completed one, following Slice 2's format exactly: what landed, then a "What it cost, and what Slice 4 inherits" list. Record every correction this slice made to an earlier prediction — including that `ICommandStore` returns `Result` rather than throwing, which the design spec initially got wrong — because that honest-correction habit is what makes this file worth reading.

- [ ] **Step 4: Verify the whole thing green**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 5: Commit and open the pull request**

```bash
git add tools/codegen clients/typescript docs ROADMAP.md
git commit -m "docs(adr): record command intake (ADR-0033)"
git push
gh pr create --title "feat(entities): command intake (Slice 3)" --body "..."
```

The PR body should summarize what landed and name the two changes outside the Entities module — the engine's `Dispatch` signature and the chassis's success-status parameter — because those are what a reviewer most needs to look at.

---

## Self-Review

**Spec coverage.** Processing model → Task 8. Outcome channel → Task 1. Chassis 202 → Task 2. Fingerprint idempotency → Tasks 4, 8, 10. Pending recovery both arms → Tasks 8, 10. Dispatch failure leaves pending → Task 8 (`DispatchAndResolve`'s catch), asserted indirectly by Task 10's resume fact. Unknown entity 404 → Tasks 8, 10. Reserved event types → Tasks 8, 10. Module and persistence → Tasks 5, 6, 9. Command id guard → Task 3. Wire contract → Task 9. Status mapping → Task 8 (`StatusFor`) and Task 9 (`WireStatus`). Testing → Tasks 5, 7, 10. Out of scope items are absent from every task, as intended.

**One spec requirement has no dedicated fact, deliberately:** "an exception out of `Dispatch` leaves the row pending and still returns 202". Forcing a lock timeout in an integration test would mean holding the entity lock from the test while a request contends for it, which is a 30-second wait by construction — a poor trade against a code path Task 10's resume fact already exercises from the other side. Recorded here rather than silently skipped; the ADR's open-edge entry names it too.

**Type consistency.** `CommandRecord` uses `DateTime` (UTC) throughout — Tasks 4, 5, 6, 7, 8, 9 all agree, and this deviates from the spec's `DateTimeOffset` sketch for the reason given in Task 4. `ICommandStore.Resolve` takes `(string, CommandStatus, string?, DateTime, CancellationToken)` in Tasks 4, 5, 6, 7, 8 identically. `DispatchOutcome` members are identical in Tasks 1 and 8. `CommandFingerprint.Of(string, string, JObject?)` is identical in Tasks 4, 8, 10.

**Known deviation from the spec, to be corrected in the spec rather than the code:** the spec's `ICommandStore` sketch names `DateTimeOffset ResolvedAt`; this plan uses `DateTime ResolvedUtc`. Fix the spec during Task 11 rather than leaving the two disagreeing.
