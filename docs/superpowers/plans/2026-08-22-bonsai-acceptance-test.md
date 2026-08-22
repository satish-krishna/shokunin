# Bonsai Acceptance Test (Slice B) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Prove the statechart runtime's reusability thesis — a second domain (`bonsai`) ships as pure data on the merged Slice A spine, the runtime assemblies unchanged, the step library growing by exactly one generic primitive (`http-call`).

**Architecture:** A new opt-in assembly `Shokunin.Workflows.Http` adds a generic `http-call` `SchemaStep` (Flurl-based, DI-constructed). `bonsai` is authored entirely as JSON — a statechart definition, a `dataSchema`, and activity workflow definitions — where `growing`'s activity calls `http-call` and routes its response to distinct outcome events via the loader's existing outcome-branching (no `bonsai`-shaped C#). The acceptance test drives the full `bonsai` lifecycle end-to-end through the Slice A spine on real Postgres.

**Tech Stack:** .NET 10, workflow-core 3.14.0 (unmodified), Newtonsoft.Json, Flurl.Http, EF Core / Postgres, xUnit + FluentAssertions, Testcontainers Postgres (`PostgresFixture`).

**Spec:** `docs/superpowers/specs/2026-08-22-activity-spine-and-second-domain-design.md` (the Slice B section is the authority). Branch `feat/bonsai-acceptance-test` off the merged `main` (Slice A, PR #19).

## Global Constraints

- **.NET 10; SDK pinned `10.0.102`.** Central package management: package versions live in `Directory.Packages.props` (a `<PackageReference>` in a csproj carries NO `Version`).
- **Build and test with `dotnet test Shokunin.sln -maxcpucount:1`** — the flag is required, not optional.
- **Never fork workflow-core (ADR-0002).** Public extension points only.
- **The reusability bar (the whole point):** `engine/src/Shokunin.Statecharts` and the `engine/src/Shokunin.Workflows` core stay byte-for-byte. The ONLY new production code is the `Shokunin.Workflows.Http` assembly. `bonsai` is JSON fixtures only — no `bonsai`-shaped type in any `.cs` file. **Kill switch:** if authoring `bonsai` forces a line into the runtime, or the loader cannot route `growing`'s response→event mapping as data, STOP and surface it — do not add a `bonsai`-shaped step to force green.
- **Behavior tests only.** Assert observable state — the persisted entity row, the transition log, the workflow's terminal `Data` — never internal counters.
- **Real Postgres** via `IClassFixture<PostgresFixture>`, `TestDb.NewIsolatedConnectionString`, `StatechartDbContext.Database.EnsureCreated()`.
- **DI-registration footgun:** every hand-built DI-dependent step type a workflow references MUST be `services.AddTransient<T>()`'d; every workflow definition MUST be `registry.RegisterWorkflow(...)`'d.
- **Hand-built steps set `ErrorBehavior = WorkflowErrorHandling.Terminate` (ADR-0009).** (`http-call` is loader-built, so the loader applies its `onError`; a `terminate` default is the safe author choice.)
- **US English; markdown no hard word wraps.**

## File Structure

- `engine/src/Shokunin.Workflows.Http/Shokunin.Workflows.Http.csproj` — new assembly; refs `Shokunin.Workflows` + `Flurl.Http`.
- `engine/src/Shokunin.Workflows.Http/HttpCallStep.cs` — the generic `http-call` step + its `HttpCallIn`/`HttpCallOut` DTOs.
- `engine/tests/Shokunin.Workflows.Http.Tests/` — the step's isolated unit test (Flurl `HttpTest`, same-thread).
- `engine/tests/Shokunin.Statecharts.Durable.Tests/fixtures/bonsai.statechart.json`, `assess-wf.json`, `style-wf.json` — `bonsai` as data.
- `engine/tests/Shokunin.Statecharts.Durable.Tests/BonsaiAcceptanceTests.cs` — the crux test (Task 2) + the full-lifecycle acceptance test (Task 4).
- `Directory.Packages.props` — add the `Flurl.Http` version.
- `Shokunin.sln` — add the two new projects.

---

### Task 1: `Shokunin.Workflows.Http` assembly + the `http-call` step

**Files:**
- Create: `engine/src/Shokunin.Workflows.Http/Shokunin.Workflows.Http.csproj`, `HttpCallStep.cs`
- Create: `engine/tests/Shokunin.Workflows.Http.Tests/Shokunin.Workflows.Http.Tests.csproj`, `HttpCallStepTests.cs`
- Modify: `Directory.Packages.props` (add `Flurl.Http`), `Shokunin.sln` (add both projects via `dotnet sln add`).
- Reference: `service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/KataLaunchStep.cs` (the DI-constructed `SchemaStep` pattern to mirror), `engine/src/Shokunin.Workflows/Steps/SchemaStep.cs` (the base).

**Interfaces:**
- Produces: `HttpCallStep : SchemaStep<HttpCallIn, HttpCallOut>` (stepType key `http-call`), consumed by Tasks 2 and 4. DTOs:

```csharp
public sealed class HttpCallIn
{
    [JsonProperty("url")]     public string Url { get; set; } = "";
    [JsonProperty("method")]  public string Method { get; set; } = "GET";
    [JsonProperty("body")]    public JToken? Body { get; set; }
    [JsonProperty("headers")] public Dictionary<string, string>? Headers { get; set; }
}

public sealed class HttpCallOut
{
    // JsonProperty REQUIRED: SchemaStep writes output via JToken.FromObject (PascalCase by default),
    // but downstream JSON reads camelCase paths (e.g. outcomeFrom "response.body.status"). Without
    // these attributes the keys land PascalCase and every downstream path silently misses — the exact
    // KataLaunchOut footgun.
    [JsonProperty("status")] public int Status { get; set; }
    [JsonProperty("body")]   public JToken Body { get; set; } = JValue.CreateNull();
}
```

`HttpCallStep` injects a Flurl client and issues the call in `Execute` (DI-constructed like `KataLaunchStep`, NOT Flurl static extensions):

```csharp
public sealed class HttpCallStep : SchemaStep<HttpCallIn, HttpCallOut>
{
    private readonly IFlurlClient _client;
    public HttpCallStep(IFlurlClient client) => _client = client;

    protected override async Task<HttpCallOut> Execute(HttpCallIn input, IStepExecutionContext ctx)
    {
        var req = _client.Request(input.Url);
        if (input.Headers is not null) req = req.WithHeaders(input.Headers);
        var method = new HttpMethod(input.Method);
        var content = input.Body is null ? null : new StringContent(input.Body.ToString(Formatting.None), Encoding.UTF8, "application/json");
        var resp = await req.AllowAnyHttpStatus().SendAsync(method, content == null ? null : new CapturedStringContent(input.Body!.ToString(Formatting.None), "application/json")).ConfigureAwait(false);
        var raw = await resp.GetStringAsync().ConfigureAwait(false);
        JToken body = string.IsNullOrEmpty(raw) ? JValue.CreateNull() : SafeParse(raw);
        return new HttpCallOut { Status = resp.StatusCode, Body = body };
    }

    private static JToken SafeParse(string raw)
    {
        try { return JToken.Parse(raw); } catch (JsonReaderException) { return new JValue(raw); }
    }
}
```

(Note: the exact Flurl 4.x send API — `IFlurlRequest.SendAsync(HttpMethod, HttpContent)` and `.AllowAnyHttpStatus()` so a non-2xx does not throw — the implementer verifies the precise overloads against the pinned Flurl version. `AllowAnyHttpStatus` matters: a generic `http-call` must surface a 4xx/5xx as `{status}`, not throw.)

- [ ] **Step 1: Scaffold the assembly + package.** `dotnet new classlib` the two projects (or hand-author the csprojs mirroring `engine/src/Shokunin.Locking/Shokunin.Locking.csproj`'s minimal shape). `Shokunin.Workflows.Http.csproj` refs `Shokunin.Workflows` + `<PackageReference Include="Flurl.Http" />` (no Version). Add `<PackageVersion Include="Flurl.Http" Version="4.0.2" />` to `Directory.Packages.props` (verify 4.0.2 is the current stable; bump if newer). `dotnet sln add` both. Build to confirm resolution.
- [ ] **Step 2: Write the failing unit test.** In `HttpCallStepTests`, construct `HttpCallStep` directly with a Flurl client and drive `RunAsync` over a JObject; use Flurl `HttpTest` (same-thread here, so ambient interception is fine) to return a canned `200 {"status":"ready"}`:

```csharp
[Fact]
public async Task Http_call_writes_status_and_parsed_body()
{
    using var httpTest = new HttpTest();
    httpTest.RespondWith("{\"status\":\"ready\"}", 200);
    var step = new HttpCallStep(new FlurlClient()) { Binder = new JsonPathBinder(), InputPath = "$.request", OutputPath = "$.response" };
    var data = new JObject { ["request"] = new JObject { ["url"] = "http://bonsai.test/assess", ["method"] = "GET" } };
    await step.RunAsync(FakeCtx(data));   // a minimal IStepExecutionContext double wrapping `data`
    ((int)data["response"]!["status"]!).Should().Be(200);
    data["response"]!["body"]!["status"]!.Value<string>().Should().Be("ready");
}
```

- [ ] **Step 3: Run it, verify it fails** (`HttpCallStep` missing): `dotnet test engine/tests/Shokunin.Workflows.Http.Tests -maxcpucount:1`.
- [ ] **Step 4: Implement `HttpCallStep` + DTOs**, verify the test passes. (If constructing a minimal `IStepExecutionContext` double is fiddly, model it on how existing `SchemaStep` unit tests drive `RunAsync` — search the repo for a direct `RunAsync` call in tests; otherwise test via the loader as Task 2 does and keep this unit test minimal.)
- [ ] **Step 5: Commit** (`feat(workflows-http): generic http-call step (Flurl, DI-constructed)`).

### Task 2 (THE CRUX): `assess-wf` — response→event mapping as pure JSON

This is the acceptance test's real content, isolated and proven BEFORE the full lifecycle. If it cannot be authored as data, the thesis has cracked — stop and surface it.

**Files:**
- Create: `engine/tests/Shokunin.Statecharts.Durable.Tests/fixtures/assess-wf.json`
- Test: add to `engine/tests/Shokunin.Statecharts.Durable.Tests/BonsaiAcceptanceTests.cs`
- Modify: `engine/tests/Shokunin.Statecharts.Durable.Tests/Shokunin.Statecharts.Durable.Tests.csproj` (ProjectReference → `Shokunin.Workflows.Http`).
- Reference: `engine/tests/Shokunin.Workflows.Tests/LoaderBranchingTests.cs` (the `outcomes`/`outcomeFrom`/`default` JSON shape), `engine/tests/Shokunin.Statecharts.Durable.Tests/EmitOutcomeStep.cs` (the constant-emit step + its JMESPath backtick-literal authoring), Slice A's `fixtures/build-wf.json` (the emit activity shape).

**`assess-wf.json`** — one activity, `inputLanguage: "jmespath"` (needed for the emit steps' backtick literals; `outcomeFrom` is then a JMESPath expression, `outputPath` is always JSONPath per `SchemaStep`):

```json
{
  "id": "assess-wf",
  "version": 1,
  "inputLanguage": "jmespath",
  "steps": [
    {
      "id": "call",
      "stepType": "http-call",
      "inputPath": "`{\"url\":\"http://bonsai.local/assess\",\"method\":\"GET\"}`",
      "outputPath": "$.response",
      "outcomeFrom": "response.body.status",
      "outcomes": { "ready": "emit-ready", "pending": "emit-pending" },
      "onError": { "behavior": "terminate" }
    },
    { "id": "emit-ready",   "stepType": "emit-outcome", "inputPath": "`{\"event\":\"assess.ready\"}`" },
    { "id": "emit-pending", "stepType": "emit-outcome", "inputPath": "`{\"event\":\"assess.pending\"}`" }
  ]
}
```

(The `url` is a constant literal — the fake handler intercepts every call regardless of URL, and a real domain would carry its endpoint in the activity JSON exactly like this: still pure data.)

**Interfaces:**
- Consumes: `HttpCallStep` (Task 1, stepType `http-call`), `EmitOutcomeStep` (Slice A, stepType `emit-outcome`).
- Produces: proof that a data-only activity turns an HTTP response into a distinct terminal `{event}` — the pattern `bonsai` relies on.

**The DI-injected fake Flurl client (the testing linchpin — read this):** the acceptance test (Task 4) runs `assess-wf` on workflow-core's BACKGROUND threads, where Flurl's `AsyncLocal` `HttpTest` ambient context does NOT reach — the call would hit the real network. So for anything that runs an activity through the host (Task 2's loader-run and Task 4), register a Flurl client backed by a FAKE `HttpMessageHandler` via DI (thread-agnostic), NOT `HttpTest`:

```csharp
// A stateful fake handler: first call -> pending, second -> ready.
sealed class QueueHandler : HttpMessageHandler
{
    private readonly Queue<string> _bodies;
    public QueueHandler(params string[] jsonBodies) => _bodies = new(jsonBodies);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
           { Content = new StringContent(_bodies.Count > 1 ? _bodies.Dequeue() : _bodies.Peek(), Encoding.UTF8, "application/json") });
}
// Register: services.AddSingleton<IFlurlClient>(new FlurlClient(new HttpClient(handler)));
// (Flurl 4.x: a FlurlClient wraps a supplied HttpClient/inner handler — verify the exact ctor/builder;
//  IFlurlClientCache is the alternative if the step resolves a named client.)
```

- [ ] **Step 1: Write the failing crux test.** Build a workflow host with the loader plumbing (mirror `DurableTransitionTests.BuildHost`'s loader block), register stepTypes `http-call`→`HttpCallStep` and `emit-outcome`→`EmitOutcomeStep`, register a DI Flurl client backed by a `QueueHandler("{\"status\":\"pending\"}")` (single response), load `assess-wf.json`, `StartWorkflow("assess-wf", seed)`, poll to `Complete`, and assert the terminal `Data` has `event == "assess.pending"`. Add a second case with `QueueHandler("{\"status\":\"ready\"}")` asserting `event == "assess.ready"`.
- [ ] **Step 2: Run it, verify it fails** (`http-call` unregistered / `assess-wf.json` missing): `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests --filter Assess -maxcpucount:1`.
- [ ] **Step 3: Author `assess-wf.json` + wire the test host + the DI fake Flurl client.** Make both cases pass. **KILL SWITCH:** if the loader will not route the `http-call` outcome to the emit steps as JSON — e.g. `outcomeFrom` cannot read the parsed response, or outcome-matching fails on the string status — STOP. Do not add a bonsai-shaped C# step. Write up exactly what the loader could not express (that is the acceptance-test finding) and surface it before proceeding.
- [ ] **Step 4: Run both cases green,** then the whole durable suite green.
- [ ] **Step 5: Commit** (`test(statecharts): assess-wf proves response->event mapping is pure data (Slice B crux)`).

### Task 3: `bonsai` as data — statechart + dataSchema + `style-wf`

**Files:**
- Create: `fixtures/bonsai.statechart.json`, `fixtures/style-wf.json`
- Test: add a load/validate test to `BonsaiAcceptanceTests.cs`
- Reference: `fixtures/feature.statechart.json` (the statechart shape: `entityType`/`dataSchema`/`initial`/`states`/`on`), `fixtures/build-wf.json` (the emit activity shape).

**`bonsai.statechart.json`:**

```json
{
  "entityType": "bonsai",
  "version": 1,
  "dataSchema": {
    "type": "object",
    "properties": { "cultivar": { "type": "string" } },
    "required": ["cultivar"]
  },
  "initial": "seedling",
  "states": {
    "seedling": { "on": { "planted": [ { "to": "growing" } ] } },
    "growing":  { "activity": "assess-wf",
                  "on": { "assess.ready":   [ { "to": "shaped" } ],
                          "assess.pending": [ { "to": "growing" } ] } },
    "shaped":   { "activity": "style-wf",
                  "on": { "styled": [ { "to": "displayed" } ] } },
    "displayed": { "terminal": true }
  }
}
```

`seedling` has no activity → `WaitingOnHuman` (the reused HITL/park feature); `planted` is the intake event. `growing` self-loops on `assess.pending` and advances on `assess.ready`. `style-wf.json` is a one-step emit activity (mirror `build-wf.json`), `inputLanguage: "jmespath"`, emitting `` `{"event":"styled"}` ``.

- [ ] **Step 1: Write the failing test** — `StatechartLoader.Load(bonsai.statechart.json)` succeeds, `entityType == "bonsai"`, `initial == "seedling"`, `growing` has activity `assess-wf` and the two `on` edges; `style-wf.json` loads and runs to `Complete` emitting `event == "styled"` (via the Task 2 host wiring, no http needed).
- [ ] **Step 2: Run it, verify it fails** (fixtures missing).
- [ ] **Step 3: Author the two fixtures,** make the test pass.
- [ ] **Step 4: Run green.**
- [ ] **Step 5: Commit** (`test(statecharts): bonsai statechart + style-wf as data`).

### Task 4: The acceptance test — full `bonsai` lifecycle through the Slice A spine

**Files:**
- Test: add `Bonsai_walks_full_lifecycle_as_data_through_the_spine` to `BonsaiAcceptanceTests.cs`
- Reference: `DispatcherLifecycleTests.cs` / `FeatureOnRealActivitiesTests.cs` (the full-spine `BuildHost` + poll template — launcher + subscriber + sweep + dispatcher + escalation registrations).

**Interfaces:**
- Consumes: everything — the merged Slice A spine (`WorkflowActivityLauncher`, `ActivityLifecycleSubscriber`, `ActivitySweep`, `StatechartDispatcher`), `http-call` (Task 1), `EmitOutcomeStep`, and the `bonsai` fixtures (Tasks 2–3), plus the DI fake Flurl client (Task 2).

**Behavior to assert (observable):** wire the full spine as `FeatureOnRealActivitiesTests` does, but with `bonsai.statechart.json` as the definition; register `http-call`/`emit-outcome` stepTypes, the three activity workflow defs (`assess-wf`, `style-wf`), and a DI Flurl client backed by `QueueHandler("{\"status\":\"pending\"}", "{\"status\":\"ready\"}")` (pending then ready). Then:

```csharp
await dispatcher.Create("b1", new JObject { ["cultivar"] = "juniper" });   // -> seedling (WaitingOnHuman)
await dispatcher.Dispatch("b1", new StateEvent("planted", By: "user:gardener"));  // the ONLY manual dispatch
// growing: assess-wf runs (http pending) -> assess.pending -> self-loop growing -> assess-wf runs (http ready)
//          -> assess.ready -> shaped -> style-wf -> styled -> displayed. All via the subscriber.
// poll entity + log until state=="displayed" (mirror the DispatcherLifecycleTests poll)
loaded!.State.Should().Be("displayed");
loaded.Status.Should().Be(EntityStatus.Completed);
hops.Should().ContainInOrder(
    "seedling-planted->growing",
    "growing-assess.pending->growing",   // the self-loop hop — the http-driven branch, twice
    "growing-assess.ready->shaped",
    "shaped-styled->displayed");
```

- [ ] **Step 1: Write the failing acceptance test** (mirror the full-spine `BuildHost`; swap in `bonsai.statechart.json` + the DI fake Flurl client with the two-response queue).
- [ ] **Step 2: Run it, verify it fails** (before the wiring is complete): `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests --filter Bonsai -maxcpucount:1`.
- [ ] **Step 3: Make it pass** using ONLY fixture JSON + the generic `http-call` step + the existing spine. If it cannot pass without touching `engine/src/Shokunin.Statecharts` — STOP (kill switch), surface exactly what the runtime could not do as data.
- [ ] **Step 4: Run the whole durable suite green** twice (the lifecycle + self-loop is timing-sensitive; prefer a longer poll deadline over a sleep).
- [ ] **Step 5: Commit** (`test(statecharts): bonsai second-domain acceptance test — a new domain is data`).

### Task 5: The runtime-unchanged proof (verification, not a brittle test)

**Files:** none (a verification gate + a note; no code).

- [ ] **Step 1: Verify the runtime is untouched.** Run `git diff --stat main -- engine/src/Shokunin.Statecharts engine/src/Shokunin.Workflows` and confirm it is EMPTY — the branch changed neither the statechart runtime nor the workflow-engine core. The only new production project is `Shokunin.Workflows.Http`.
- [ ] **Step 2: Verify `bonsai` is data-only.** `git diff --stat main -- engine/tests/**/fixtures` shows the new `bonsai`/`assess-wf`/`style-wf` JSON; grep the test tree confirms no `bonsai`-named `.cs` type. The only new `.cs` is the generic `HttpCallStep` + its tests.
- [ ] **Step 3: Record the result** in the PR description as the acceptance-test proof (empty runtime diff + green data-only lifecycle test). No in-suite git-diff test is written — it is brittle and reads as a gimmick.

---

## Self-review

**Spec coverage (Slice B section):**
- "`http-call` a real generic primitive in a new opt-in `Shokunin.Workflows.Http` assembly, Flurl, DI-constructed" → Task 1.
- "response→event mapping expressed as JSON (the thesis crux)" → Task 2 (the isolated proof, kill-switch guarded).
- "`bonsai` as data — statechart + dataSchema + activity defs" → Tasks 2 (`assess-wf`) + 3 (`bonsai.statechart` + `style-wf`).
- "the full `bonsai` lifecycle end to end as data on real Postgres through the spine, incl. the self-loop hop" → Task 4.
- "runtime-unchanged proof = empty git diff + data-only passing test, not a brittle in-suite git test" → Task 5.
- "reused runtime feature (HITL/park)" → `seedling` parks `WaitingOnHuman` (Task 3 statechart, asserted in Task 4).
- Out of scope (HTTP intake, `TimedOut`, failure-routing) → none planned.

**Placeholder scan:** every task carries concrete files, real JSON, and real assertions. Two spots name a verification-the-implementer-must-do rather than fixed code — the exact Flurl 4.x send/client API and the minimal `IStepExecutionContext` double — both flagged explicitly with the fallback (drive via the loader), not left as silent TBDs.

**Type consistency:** `HttpCallStep : SchemaStep<HttpCallIn, HttpCallOut>`; `HttpCallOut` uses `[JsonProperty("status")]`/`[JsonProperty("body")]` so the JSON path `response.body.status` resolves (the KataLaunchOut footgun). stepType keys `http-call`/`emit-outcome` are consistent across `assess-wf.json`, the crux test, and the acceptance test. `assess-wf` uses `inputLanguage:"jmespath"` throughout (backtick literals + JMESPath `outcomeFrom`; `outputPath` stays JSONPath per the `SchemaStep` contract). Activity ids `assess-wf`/`style-wf` match `bonsai.statechart.json`'s `activity` names. The event vocabulary (`planted`/`assess.ready`/`assess.pending`/`styled`) is consistent between the statechart `on` map and the activities' emitted `{event}`.

## Execution note

Tasks are ordered so the crux (Task 2 — the response→event branch as data) is proven before the full lifecycle (Task 4). Task 2's kill switch is the real decision point: if the loader cannot express the mapping as data, the acceptance test has found the crack, and the honest move is to stop and surface it, not to smuggle in a `bonsai`-shaped step.
