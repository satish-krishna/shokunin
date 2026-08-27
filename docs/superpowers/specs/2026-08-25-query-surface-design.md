# Slice 4 — query surface

- Date: 2026-08-25
- Status: approved, not yet implemented
- Depends on ADR-0001 (engine/service split), ADR-0021 (per-provider adapters), ADR-0027 (request pipeline), ADR-0029 (provider-owned schema), ADR-0031 (definition catalog), ADR-0032 (runtime hosting), ADR-0033 (command intake).

## Purpose

A caller can today read one entity by id and one definition by id, but cannot ask "what is there?" — `GET /v1/entities` does not exist, and `GET /v1/definitions` returns an unpaged, unsortable, unfilterable list built from a full scan folded in application memory. This slice adds a query surface over both: a cross-provider `IEntityQuery` port with keyset paging and filters, `GET /v1/entities`, and the catalog's inherited query gaps closed in the same paging idiom rather than a second one.

It also closes the definition id validation gap, which is not a query concern but is the last open item the ROADMAP assigns to this slice, and which is now a three-line reuse of machinery that already shipped.

## Scope

In scope:

- A new engine-level `IEntityQuery` port, implemented on the EF, Mongo, and in-memory adapters, proven by one shared contract test run against each.
- A `CreatedUtc` column on `EntityInstance` and both stored row shapes, with migrations and indexes.
- `GET /v1/entities` with keyset paging, sorting, and filters on `type`, `state`, and `status`.
- The catalog's latest-per-id query rewritten to run in the database rather than in application memory.
- Paging, client-controlled sort order, and a partial-name filter on `GET /v1/definitions`.
- A definition id guard reusing `ResourceId`.

Out of scope, and why:

- **An `assignee` filter.** The ROADMAP's Slice 4 line names one, but no such field exists on `EntityInstance`, `EntityRow`, or `EntityDocument`, and nothing in the system ever writes one. Filtering on a field that is permanently null is machinery with no behavior. It belongs to whatever slice introduces human assignment, at which point it is one nullable column and one filter clause on top of the shape this slice builds.
- **Fixing `EntityInstance.ClosedAt` being `DateTimeOffset?`** while every other timestamp in the codebase is a UTC `DateTime`. The inconsistency is real and was seen while writing this spec. It is a wire-visible change to a shipped field with nothing to do with querying, and it is recorded here so a future reader knows it was deliberate rather than missed.
- **Composite indexes per filter combination.** See "Known limits" below.
- **A total count in the list response.** A count is a second scan of exactly the kind this slice exists to remove, and it is stale by the time a client renders it.

## Decisions

### Assignee is cut, not faked

Settled above. The alternative considered and rejected was filtering into the `Data` JSON blob by path: on Mongo that pushes down cleanly, but EF Core 8 stores `Data` as a Json.NET-serialized blob that is not queryable server-side, so Postgres would degrade to fetch-everything-then-filter-in-memory. That is provider divergence in precisely the place ADR-0021 exists to prevent it, and it would reintroduce the scan problem this slice removes.

### The port lives in the engine and is asynchronous

`IEntityQuery` sits in `Shokunin.Statecharts.Runtime` beside `IEntityStore`, implemented in `Shokunin.Persistence.EntityFramework`, `Shokunin.Persistence.Mongo`, and the in-memory adapter — the ADR-0021 shape every other cross-provider port already follows.

It lives in the engine rather than in `Shokunin.Modules.Entities` because the `entities` table is owned by `StatechartDbContext` and the `entities` collection by the Mongo adapter. A service-side query assembly would need a second EF context mapping the same table, which means two migration histories over one table — the exact failure ADR-0029 exists to prevent.

It is asynchronous even though its sibling `IEntityStore` is synchronous. `IEntityStore`'s synchrony is a decision, not an accident: it is called from inside workflow-core step bodies during a synchronous, lock-held transition run (ADR-0022, ADR-0023). `IEntityQuery` has no such caller — its only caller is an HTTP handler, and both providers' paging APIs are async-native. Making it synchronous would mean blocking a request thread on a paged scan to buy symmetry with a constraint this port does not share. The XML doc on the port states this, so the inconsistency is not "cleaned up" later by someone who reads only the shape.

### Keyset paging on a composite key, with the cursor owned by transport

The port speaks typed keyset positions. The opaque wire cursor is a transport concern and the stores never see it.

```csharp
public sealed record EntityKey(DateTime CreatedUtc, string Id);

public sealed record EntityQuery(
    string? EntityType,
    string? State,
    EntityStatus? Status,
    EntitySort Sort,
    SortOrder Order,
    EntityKey? After,
    int Limit);

public sealed record EntityPage(IReadOnlyList<EntityInstance> Items, EntityKey? Next);

public interface IEntityQuery
{
    Task<EntityPage> Query(EntityQuery q, CancellationToken ct);
}
```

A small generic codec in `Shokunin.Web` encodes a key as base64url over `{v:1, k:[...], f:"<hash>"}`, where `f` is a hash of the filter set plus sort plus order. A cursor presented against a different filter set is a `400`, not a silently gap-ridden page. Cursors carry position only; the client resends its filters and the server checks they agree.

This placement removes the need for a new shared paging library. The engine cannot reference `Shokunin.SharedKernel` (ADR-0001), so a codec used by both the engine adapters and the Definitions module would otherwise need a new project sitting beneath both. Putting the wire format where the wire is also makes the port trivially testable with plain records, and the base64, versioning, and hash logic testable once, at transport, with no database involved.

The accepted cost: two endpoints must each round-trip the codec correctly and nothing structurally forces them to. This does not earn an analyzer rule; the codec is generic and each endpoint's use of it is three lines.

### The wire contract

Query string on both endpoints: `?limit=&cursor=&sort=&order=` plus per-endpoint filters.

| | Entities | Definitions |
|---|---|---|
| Filters | `type`, `state`, `status` (exact match) | `kind`, `includeDeprecated`, `name` (contains) |
| `sort` | `createdUtc` (default), `id` | `createdUtc` (default), `id` |
| `order` | `desc` default on `createdUtc`, `asc` on `id` | same |

Response is `{ items: [...], nextCursor: "..." | null }`. Limit defaults to 50, hard maximum 200, and a larger value is a `400` rather than a silent clamp — silent clamping is how a client convinces itself it read the whole set.

`DefinitionSummary` already carries `CreatedUtc`, so the catalog gets the useful sort with no schema change. Only entities need the new column.

### String ordering is pinned to byte order on every provider

This is the subtlest decision in the slice and the easiest to undo by accident.

Both stores today sort in application memory with `StringComparer.Ordinal`, so they agree by construction. Pushing the sort into the database breaks that: Postgres sorts by database collation (locale-aware, punctuation-insensitive, with its own case-folding rules) while Mongo sorts by binary byte order. `A-b` and `Ab` order differently under `en_US.UTF-8` than under binary. Because `id` is the keyset tiebreak, two providers disagreeing about ordering means a cursor walk that skips or repeats rows on one of them.

**Correction, 2026-08-26 (Task 11): the claim above is wrong, and this slice's own mutation check is what found it.** `A-b` and `Ab` do NOT order differently under `en_US.utf8` versus binary — glibc ignores punctuation at the primary collation level, so `A-b`, `A_b`, and `Ab` sort identically under both `COLLATE "C"` and a locale collation. A fact seeded with exactly this fixture passed with `UseCollation("C")` removed from the model entirely, proving nothing. What actually discriminates the two collations is case: under `C`, every uppercase letter (0x41-0x5A) sorts below every lowercase letter (0x61-0x7A), so `B` precedes `a`; under a locale collation, primary-level letter ordering puts `a` first instead. The shipped fixture is `a`, `B`, `b`, expecting `B`, `a`, `b` under `C`. See ADR-0034's fuller account of the fake green and its mutation check.

The `id` columns are therefore declared `COLLATE "C"` in `OnModelCreating` — column collation, not `ORDER BY` collation. Column collation makes the index itself byte-ordered so the keyset walk still rides it; collating only in the `ORDER BY` produces an index the sort cannot use and a silent sort node. This applies to `entities.id` and `definitions.id` alike, is a model change, requires a migration, and is therefore covered by `EfModelDriftGate`.

### The latest-per-id rewrite uses a translatable join, not raw SQL

`PgDefinitionStore.List` today filters in SQL, materializes every matching row of every version, and folds to latest-per-id in application memory. Its comment correctly observes that `DISTINCT ON` has no LINQ shape on EF Core 8. The conclusion the ROADMAP drew from that — raw SQL — is avoidable. A group-max join does translate:

```csharp
from r in Definitions
join m in (from x in Definitions where <filters> group x by x.Id into g
           select new { Id = g.Key, V = g.Max(x => x.Version) })
  on new { r.Id, V = r.Version } equals new { m.Id, m.V }
```

One round trip, one `GROUP BY`, with filters, keyset, and `LIMIT` all pushed down. It is marginally slower than `DISTINCT ON` and worth it: raw SQL is invisible to `EfModelDriftGate` and to every compile-time check this repository has.

Filters apply inside the grouped subquery, preserving today's semantic exactly — `includeDeprecated=false` yields the latest *active* version even when a newer deprecated one exists.

Mongo's equivalent is `$match` (filters), `$sort {definitionId:1, version:-1}`, `$group {_id: "$definitionId", doc: {$first: "$$ROOT"}}`, `$replaceRoot`, `$match` (keyset), `$sort` (the requested order), `$limit n+1`. The second `$sort` is load-bearing rather than redundant: `$group` does not preserve input order.

### Correction to an inherited claim about scan cost

The ROADMAP states that the latest-per-id fix "rides the existing composite `(Id, Version)` primary key with no new index and no full scan". The second half overstates the result and should not be carried into the ADR unqualified.

Postgres has no loose index scan. A latest-per-id query over an index on `(id, version)` walks the entire index, emitting one row per `id` and discarding the rest. Every index entry is still touched. What the rewrite actually buys is large and worth having: discarded rows never leave the database, are never materialized into a `List<>`, and are never folded in application memory, and filters and limits now push down. The scan moved from a heap-and-network scan to an index-only scan; it did not disappear. If the catalog ever genuinely grows large, the fix is a `latest` marker column or a separate head table, which is a different slice.

### The definition id guard is a reuse, not a policy question

`ResourceId.Validate` already shipped in `Shokunin.SharedKernel` with the needed rule — non-empty, at most 200 characters, no `/` — and `EntityId` and `CommandId` are each one-line wrappers over it. `DefinitionId.Validate(id) => ResourceId.Validate(id, "A definition id")`, called in `DefinitionPublisher` and on the `{id}` routes, closes both halves of the inherited hazard: a 300-character id is a `22001` string-data truncation surfacing as a `500` on Postgres and a clean `201` on Mongo, and a `/` in an id breaks the `/v1/definitions/{id}` route.

Read routes validate and return `400` rather than `404`. An id that cannot legally exist is a malformed request, not a missing resource.

## Data model changes

`EntityInstance` gains `public required DateTime CreatedUtc { get; init; }` — `DateTime`, not `DateTimeOffset`, matching the UTC-`DateTime` convention Slice 3 corrected itself to for `CommandRecord`.

It is set at the two construction sites (`StatechartDispatcher`, `StatechartRuntime`) with `DateTime.UtcNow`, matching how `CreatedUtc` is already set in `PgDefinitionStore` and `MongoDefinitionStore`. No clock abstraction is introduced: this repository has none, and one here would be a second idiom for a field written twice and never read for logic. Contract tests construct `EntityInstance` directly and so get deterministic timestamps without one.

**Correction (2026-08-26): the "this repository has none" justification was false at this exact call site.** Both `StatechartDispatcher` and `StatechartRuntime` already inject a clock abstraction, `Func<DateTimeOffset> _clock`, and use it on the very next line to set `ClosedAt`. The final-review fix wave changed `CreatedUtc` at both sites from the raw `DateTime.UtcNow` call to `_clock().UtcDateTime`, so a single injected clock now drives both timestamps instead of one construction sourcing time from an abstraction and the next line sourcing it from the system clock directly. Contract tests are unaffected: they still construct `EntityInstance` directly and never go through either dispatcher/runtime construction site.

`EntityRow` and `EntityDocument` gain the matching member.

The Postgres migration adds the column `NOT NULL DEFAULT now()` and then drops the default, so existing rows receive a bounded lie (migration time) and future rows must supply a real value. This is acceptable only because no deployment of this system exists; that exemption expires the day one does.

Indexes: `(created_utc, id)` on Postgres, `{createdAt: -1, entityId: 1}` on Mongo, created by `MongoStatechartSchemaInitializer`.

## Known limits

**One index, not four.** The `(created_utc, id)` index serves the default sort and the keyset walk. It does not serve a selective `type` filter: a `?type=kata` query walks the `created_utc` index in order and discards non-matching rows. That is acceptable at low cardinality and poor on a large table with a rare type. Four composite indexes for filter combinations nobody has profiled is a worse trade than recording the limit.

**Name matching is ASCII case-insensitive by contract.** Postgres `ILIKE` case-folds by the column's collation; Mongo's `i` regex uses simple Unicode folding. They agree on ASCII and can disagree beyond it. The `COLLATE "C"` decision above makes this better rather than worse: under `C`, `ILIKE` folds ASCII bytes only, which is precisely what Mongo's simple folding does for ASCII, so the two providers agree by construction over the range the contract covers. The contract test asserts ASCII only rather than encoding a behavior that would break on the first non-ASCII id, which `ResourceId` does not currently forbid.

**User input into the name filter must be escaped.** An unescaped `%` or `_` on Postgres turns the filter into a match-anything and quietly returns the whole catalog; Mongo needs `Regex.Escape` for the same reason.

**Keyset paging does not give a stable snapshot.** A row created ahead of the cursor position appears in a later page. This is inherent to keyset paging and is the correct trade against offset paging's drift under concurrent writes.

## Breaking changes

`GET /v1/definitions` is a shipped endpoint with a committed TypeScript client generated from it. Two changes to it are deliberate:

1. The response gains `nextCursor` and truncates at `limit`.
2. The default order changes from hardcoded `id` ascending to `createdUtc` descending.

`POST /v1/definitions` begins returning `400` for ids it previously accepted, or previously failed on with a `500`.

`IDefinitionStore.List` changes its return type from `Task<IReadOnlyList<DefinitionSummary>>` to `Task<DefinitionPage>`. One production caller, plus `FakeDefinitionStore` in the test suite.

Each of these requires `bun run codegen` with `tools/codegen/openapi.json` and `clients/typescript/` committed, or CI's `codegen-drift` job fails the pull request. Regenerating requires `docker compose up -d` first, because `Program.cs` reads its connection string eagerly before `builder.Build()`.

## Endpoints

`GET /v1/entities` — `ListEntitiesEndpoint` (Transport) to `EntityLister` (Domain, beside `EntityReader`) to `IEntityQuery`.

The list item is a new `EntitySummaryResponse`, not the existing `EntityResponse`, and it drops `Data`. Two concrete reasons: an entity's `Data` is unbounded and a 50-item page would be dominated by it, exactly as `DefinitionSummary` drops `Text`; and `Data` is `JsonElement?`, which is the known codegen trap that generates as `void | null` in the TypeScript client. The point read keeps `Data` and keeps the poor generated type — unchanged, and not this slice's problem — but the list endpoint has no reason to inherit it.

`ListEntitiesRequest` carries `limit`, `cursor`, `sort`, `order`, `type`, `state`, and `status`, so it has public properties and does not hit `FastEndpoints.Swagger`'s parameterless-GET `NotSupportedException`.

## Testing

`EntityQueryContractTests` joins `engine/tests/Shokunin.Persistence.Contract.Tests` beside `EntityStoreContractTests`, subclassed by the Postgres and Mongo test projects. `DefinitionStoreContractTests`, already in `Shokunin.IntegrationTests` and already subclassed both ways, grows the paging, sort, and name facts. No new test project and no new mechanism.

`InMemoryEntityStore` implements `IEntityQuery` with LINQ over its dictionary using ordinal string comparison — which is what `COLLATE "C"` and Mongo binary ordering both reduce to, so all three agree by construction rather than by luck. Leaving it unimplemented would put a `NotImplementedException` in the path of whoever next writes a runtime test.

Five facts carry this slice. Each is mutation-checked per ADR-0033's lesson — delete the mechanism under test and confirm the fact goes red — rather than trusted because it is green.

1. **A full keyset walk equals an unpaged read.** Paging the whole set at `limit=3` concatenates to the same sequence, with no duplicate and no omission. Goes red if the keyset predicate uses `<=` instead of `<`, or drops the `id` tiebreak.
2. **Ties do not break the walk.** Several entities sharing one `CreatedUtc` to the tick, spanning a page boundary. This is the fact that actually proves the composite cursor: a single-field cursor passes fact 1 and fails this one. This is the fact most likely to catch a real defect during implementation.
3. **Provider ordering agrees.** A mixed-case, punctuation-bearing ASCII id set that orders differently under `en_US.UTF-8` than under `C`. Goes red the moment the column collation is dropped. Its comment states why it exists, because it is the fact a future reader is most likely to "clean up". **Correction, 2026-08-26 (Task 11): this fixture shape is wrong — see the correction under "String ordering is pinned to byte order on every provider" above.** Punctuation does not discriminate the two collations; case does. The shipped fixture is a case-based ASCII id set (`a`, `B`, `b`), not a punctuation-bearing one, found by the mutation check this fact's own description calls for. See ADR-0034.
4. **A cursor minted under one filter set is rejected against another** with a `400`, rather than serving a silently gap-ridden page.
5. **A `limit` above the maximum is a `400`, not a clamp.**

`OpenApiDocumentTests` gains a declared-status fact per new list endpoint. `FakeDefinitionStore` updates to the new `List` signature. Everything runs through `dotnet test Shokunin.sln -maxcpucount:1`.

## Order of work

1. Collation and `CreatedUtc` migrations, with the drift-gate facts. Schema first, because everything downstream reads it and a migration discovered late is the expensive one.
2. `IEntityQuery`, the in-memory implementation, and `EntityQueryContractTests` red; then EF; then Mongo.
3. The `Cursor` codec in `Shokunin.Web`, tested standalone with no database.
4. `GET /v1/entities`.
5. Definitions: the latest-per-id rewrite first, proven behavior-preserving by the existing `DefinitionStoreContractTests` staying green; then paging, sort, and name on top.
6. The definition id guard.
7. Codegen, ADR, ROADMAP.

Step 5's ordering is the point. Rewriting the query with the old tests green proves the rewrite preserves behavior before new behavior lands on top of it. Doing both at once means a failure could be either.

## Follow-ons this slice does not close

- `EntityInstance.ClosedAt` remains `DateTimeOffset?` against a codebase convention of UTC `DateTime`.
- The entity point read still returns `Data` as `JsonElement?` and still generates as `void | null` in the TypeScript client.
- Filter-specific composite indexes, if profiling ever justifies them.
- A `latest` marker column or head table for the catalog, if the definitions table ever grows large enough that an index-only scan per list is too much.
