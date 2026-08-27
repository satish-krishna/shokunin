# 34. Query surface: an asynchronous engine port, a transport-owned cursor, and a group-max join in place of an in-memory fold

Status: accepted

## Context

Slice 3 closed command intake but left the ROADMAP's Slice 4 line pointing at a real gap: a caller can read one entity by id and one definition by id, but cannot ask "what is there?" `GET /v1/entities` did not exist, and `GET /v1/definitions` returned an unpaged, unsortable, unfilterable list built by scanning every row of every version of every definition and folding to latest-per-id in application memory.

This ADR records the decisions behind the query surface that closes both gaps, plus several findings surfaced only during implementation that the design spec (`docs/superpowers/specs/2026-08-25-query-surface-design.md`) either did not anticipate or stated as a risk that materialized.

## Decision

### `IEntityQuery` is a separate, asynchronous port in the engine

`IEntityQuery` sits in `Shokunin.Statecharts.Runtime` beside `IEntityStore`, implemented on the EF, Mongo, and in-memory adapters, proven by one shared contract test (`EntityQueryContractTests`) run against each. Two questions had to be settled, not one: where the port lives, and why it is asynchronous when its sibling is not.

It lives in the engine, not in `Shokunin.Modules.Entities`, because the `entities` table is owned by `StatechartDbContext` and the `entities` collection by the Mongo adapter. A service-side query assembly would need a second EF context mapping the same table — two migration histories over one table, the exact failure ADR-0029 exists to prevent.

It is asynchronous even though `IEntityStore` is synchronous by deliberate design (ADR-0022, ADR-0023: `IEntityStore` is called from inside workflow-core step bodies during a synchronous, lock-held transition run, where blocking is the point). `IEntityQuery` has no such caller — its only caller is an HTTP handler — and both providers' paging APIs are async-native. Making it synchronous would block a request thread on a paged scan to buy symmetry with a constraint this port does not share. The port's own XML doc states this explicitly, so the inconsistency is not "fixed" later by a reader who sees only the shape.

Rejected: more methods on `IEntityStore`. That would force every implementation of a synchronous port to also implement paging, either by blocking on an async call underneath (defeating the purpose of the split) or by making the whole port asynchronous (breaking every existing lock-held call site). Rejected: a service-side port over its own EF context. Same table, two owners — precisely what ADR-0029 was written to prevent.

### The cursor codec lives at transport; no shared paging library exists

The port speaks typed keyset positions (`EntityKey`, `DefinitionKey`) — plain records, no encoding. A small generic codec in `Shokunin.Web` (`Cursor.Encode`/`Cursor.Decode`) turns a key into an opaque base64url string over `{v:1, k:[...], f:"<hash>"}`, where `f` hashes the filter set plus sort plus order so a cursor minted under one filter set is rejected against another with a `400` rather than serving a silently gap-ridden page.

No shared paging project was created for this. The engine cannot reference `Shokunin.SharedKernel` (ADR-0001), so a codec shared by the engine's query adapters and the Definitions module's endpoint would need a new project sitting beneath both — machinery this slice does not need to justify for two call sites. The accepted cost: two endpoints (`ListEntitiesEndpoint`, `ListDefinitionsEndpoint`) must each round-trip the codec correctly, and nothing structurally forces them to; this does not earn an analyzer rule because the codec is generic and each endpoint's use of it is three lines.

### `COLLATE "C"`: closing a cross-provider ordering divergence, on a fact that was originally worthless

Both stores previously sorted in application memory with `StringComparer.Ordinal`, agreeing by construction. Pushing the sort into the database breaks that agreement unless corrected: Postgres sorts by database collation (locale-aware, with its own case-folding and punctuation rules) while Mongo sorts by binary byte order. Because `id` is the keyset tiebreak on every list, two providers disagreeing about string order means a cursor walk that skips or repeats rows on one of them. The `id` columns on `entities` and `definitions` are declared `COLLATE "C"` in `OnModelCreating` — column collation, not `ORDER BY` collation, because collating only in `ORDER BY` produces an index the sort cannot use and a silent sort node; column collation makes the index itself byte-ordered so the keyset walk rides it.

**The fact that was supposed to prove this was originally worthless.** The first version of `Id_ordering_is_byte_order_not_locale_order` (and its in-memory mirror, `Id_sort_is_ordinal`) seeded `"A-b"`, `"A_b"`, `"Ab"`. On at least one Postgres build, `A-b` and `Ab` sort identically under `COLLATE "C"` and under `en_US.utf8`, because glibc ignores punctuation at the primary collation level. The fact passed with `UseCollation("C")` removed from the model entirely. It was replaced with `"a"`, `"B"`, `"b"`, expecting `B, a, b` under `C` (uppercase sorts below lowercase in byte order) versus `a, B, b` under a locale collation — genuinely discriminating, and confirmed red when the collation was removed, green when restored.

The general lesson is recorded here because it generalizes past this one fact: **a fixture chosen because it LOOKS like the property under test is not the same as one that can DISCRIMINATE it.** Only the mutation check — delete the mechanism, confirm the fact goes red, restore it, confirm green — told the two apart. The worthless fixture had propagated to three places before it was caught: the design spec's own two test sketches (`docs/superpowers/plans/2026-08-25-query-surface.md`) and the entities implementation (`EntityQueryContractTests.cs`, `InMemoryEntityQueryTests.cs`); the definitions equivalent (`DefinitionStoreContractTests.Id_sort_is_byte_order_on_every_provider`) was written with the corrected fixture from the start, with a comment naming the earlier defect so a future editor does not reintroduce it.

### A second fake green of the same shape: the cursor's url-safety fact

`Cursor.Encode`'s url-safety fact originally asserted the encoded output contained no `+`, `/`, or `=` for one fixed payload. That payload's raw base64 already contained none of those three characters, so the fact passed against an `Encode` performing no url-safe transformation at all. It was replaced with a property run over 40 key lengths — walking every base64 padding remainder — plus a tripwire assertion that fails if no iteration's plain (untransformed) base64 would have contained an escapable character, so the fact now detects its own rot instead of silently repeating the original mistake.

Both fake-greens share a shape worth naming: a fixture picked for resemblance to the property under test, not for its power to falsify a broken implementation. Neither was caught by inspection; both were caught by a mutation check.

### The latest-per-id rewrite uses a translatable group-max join, not raw SQL

`PgDefinitionStore.List` previously filtered in SQL, materialized every matching row of every version, and folded to latest-per-id in application memory, with a comment correctly noting that `DISTINCT ON` has no LINQ shape on EF Core 8. The ROADMAP had concluded from that observation that the fix required raw SQL. A probe (`docs/superpowers/plans/reports/2026-08-25-ef8-group-max-probe.md`) established otherwise before the design committed to it as a plan step: a group-max join —

```csharp
from r in Definitions
join m in (from x in Definitions where <filters> group x by x.Id into g
           select new { Id = g.Key, V = g.Max(x => x.Version) })
  on new { r.Id, V = r.Version } equals new { m.Id, m.V }
```

— translates to a single statement with filters, the composite keyset predicate, ordering, and `LIMIT` all pushed down (confirmed via `ToQueryString()` against a real `DefinitionsDbContext`, no database connection needed since that method throws on untranslatable LINQ). This mattered enough to probe first because raw SQL is invisible to `EfModelDriftGate` and to every other compile-time check this repository has; a raw-SQL fallback would have reopened exactly the blind spot ADR-0029's drift gate exists to close. Mongo's equivalent is `$match` (filters), `$sort {definitionId:1, version:-1}`, `$group {_id:"$definitionId", doc:{$first:"$$ROOT"}}`, `$replaceRoot`, `$match` (keyset), `$sort` (requested order), `$limit n+1` — the second `$sort` is load-bearing, not redundant, because `$group` does not preserve input order.

### Correction to the ROADMAP's "no full scan" claim

The ROADMAP states the latest-per-id fix "rides the existing composite `(Id, Version)` primary key with no new index and no full scan." The second half overstates the result. Postgres has no loose index scan: a latest-per-id query over an index on `(id, version)` walks the entire index, emitting one row per id and discarding the rest. Every index entry is still touched.

What the rewrite genuinely removes is materialization and network transfer — discarded rows never leave the database, are never built into a `List<>`, and are never folded in application memory — and it makes filters and limits push down, which the in-memory fold could never do. The scan moved from a heap-and-network scan to an index-only scan; it did not disappear. ROADMAP.md is corrected in place alongside this ADR.

### Filters apply inside the grouped subquery, and this is load-bearing

A filter (`kind`, `includeDeprecated`, `name`) is applied inside the subquery that computes `MAX(version)` per id, not after. This preserves the pre-existing semantic exactly: `includeDeprecated=false` finds each id's latest version among only its active versions, so a listing correctly returns an older still-active version when a newer version of the same id has been deprecated. Applying the filter after grouping would instead find the newest version of an id first, discover it deprecated, and discard the entire id — silently dropping an id an entity may still be pinned to, which ADR-0031's whole-life-of-a-definition-version guarantee exists to prevent.

Pinned by `List_returns_the_latest_ACTIVE_version_when_a_newer_version_is_deprecated`, mutation-checked red on both providers by moving the filter outside the subquery. The pre-existing test suite could not distinguish the two placements at all — every fact that predated this slice passed under either placement — and this fact was added only after that coverage gap was found, not as a routine addition.

### `Enum.TryParse` accepts numeric strings; both list endpoints pair it with `Enum.IsDefined`

`Enum.TryParse<T>("99", out var value)` succeeds and yields an undefined enum value when `T` has no member `99`. Without a paired `Enum.IsDefined` check, `?sort=99` (or any query-string enum parameter) would parse successfully, fall through every switch arm that dispatches on it, and either silently reorder results or silently drop a filter — a wrong answer returned as a `200`, not a `400`. Both `ListEntitiesEndpoint` and `ListDefinitionsEndpoint` pair `Enum.TryParse` with `Enum.IsDefined` on every enum-shaped query parameter (`sort`, `order`, `status`) and reject an out-of-range value with `400`.

### Known limits

**One index, not one per filter.** The `(created_utc, id)` index (Postgres) and `{createdAt: -1, entityId: 1}` index (Mongo) serve the default sort and the keyset walk but not a selective single-field filter: `?type=kata` walks the `created_utc` index in order and discards non-matching rows. Acceptable at low cardinality, poor on a large table with a rare type. Four composite indexes for filter combinations nobody has profiled was judged a worse trade than recording the limit.

**Name matching is ASCII case-insensitive by contract, not by accident.** Postgres `ILIKE` under `COLLATE "C"` folds ASCII bytes only; Mongo's `i` regex flag uses simple Unicode folding. The two agree on ASCII and can disagree beyond it. The `COLLATE "C"` decision makes this better rather than worse: under `C`, `ILIKE`'s ASCII-only folding is exactly what Mongo's simple folding does for the ASCII range, so the two providers agree by construction over the range the contract covers.

**No total count in a list response.** A count is a second pass over exactly the kind of scan this slice exists to remove, and it would be stale by the time a client renders it.

### Two distinct snapshot limits, not one

Keyset paging has no stable snapshot in general — a row created ahead of the cursor position appears in a later page. That is the ordinary, well-understood trade against offset paging's drift under concurrent writes, and it is the only limit most keyset-paging documentation states. This slice has two such limits, not one, because the two listings' sort keys behave differently under concurrent writes.

For entities, `CreatedUtc` is `init`-only and immutable once set, so the drift is only ever the ordinary kind: a newly created row can appear ahead of the cursor, but a row already walked past never moves.

For **definitions**, the effective sort key can MOVE. The catalog orders by latest-per-id, computed by the group-max join at query time; publishing a new version of an id changes which row wins that id's grouping and therefore changes the `CreatedUtc` the listing associates with that id. An id already walked past in a descending default-order page can jump ahead of the cursor position and be SKIPPED entirely on a later page; under ascending order, the same id can instead reappear and be DUPLICATED. This is an existing id vanishing from (or reappearing in) a walk, not merely a new id arriving late — a materially different failure mode than the generic keyset caveat, and a reader given only the generic note would not infer it. It is recorded here as its own paragraph for that reason.

### Open edge, inherited rather than introduced: ordinal enum storage

`EntityRow.Status` (Postgres `integer`) and `EntityDocument.Status` (BSON `int32`, the Mongo driver's default for a .NET enum) both store `EntityStatus` by ordinal. This contradicts a convention this repository already documents at `DefinitionRow` (`service/src/Shokunin.Modules.Definitions.Persistence.Postgres/DefinitionsDbContext.cs`): persist an enum by its name, never its ordinal, because an ordinal makes reordering the enum's members a silent data corruption. Inserting a new `EntityStatus` member anywhere but the end would silently reinterpret every already-stored row on both providers, and the new `status` filter this slice adds would then match the wrong rows with no error at any layer.

This slice did not introduce the ordinal storage — it predates Slice 4 — but it did make it load-bearing for the first time, by adding a filter over that exact column. Not fixed here: changing the representation on either provider is a data migration over existing stored rows, which is out of scope for a slice whose subject is querying, not storage format.

### Open edge: provider parity holds for equal stored values, not equal written values

BSON truncates a UTC `DateTime` to millisecond precision on write; Postgres `timestamptz` keeps microsecond precision. Two entities created within the same millisecond tie on `CreatedUtc` on Mongo — resolved deterministically by the `Id` tiebreak the composite cursor already carries — and do not tie on Postgres, where the microsecond difference breaks the tie before `Id` is ever consulted. The same set of writes can therefore produce different total orderings on the two providers.

Not a live bug under ADR-0021's one-store invariant: a deployment talks to exactly one provider, and each provider's own walk stays internally consistent on its own terms. But the provider-parity claim this slice otherwise makes is narrower than it sounds — the providers agree on ordering for equal STORED values, not for equal WRITTEN values — and the contract facts seed whole-minute timestamps specifically so they never exercise this difference. A future fact that seeds sub-millisecond-spaced timestamps to prove provider parity more thoroughly would need to account for this rather than assume it away.

### `assignee` was cut, not faked

The ROADMAP's Slice 4 line named an `assignee` filter. No such field exists on `EntityInstance`, `EntityRow`, or `EntityDocument`, and nothing in the system ever writes one. Filtering on a field that is permanently null is machinery with no behavior behind it. Cut, to be added when a slice introduces human assignment — at that point it costs one nullable column plus one filter clause on top of the shape this slice built, not a redesign.

### Breaking changes

- `GET /v1/definitions` gains `nextCursor` in its response and truncates at a default limit of 50 (hard maximum 200; a larger request value is a `400`, not a silent clamp).
- `GET /v1/definitions`'s default order changes from hardcoded `id` ascending to `createdUtc` descending.
- `POST /v1/definitions` now returns `400` for an id over 200 characters or containing `/`. Previously, an over-length id produced an unhandled `500` on Postgres (a `22001` string-data-truncation error escaping the publish retry loop's catch filter) and a clean `201` on Mongo, which had no length limit at all.
- `IDefinitionStore.List` changes its return type from `Task<IReadOnlyList<DefinitionSummary>>` to `Task<DefinitionPage>`. One production caller and `FakeDefinitionStore` in the test suite were updated.
- `ListDefinitionsResponse`'s array field is renamed from `Definitions` to `Items`, matching `ListEntitiesResponse` and the design spec's wire contract (`{ items: [...], nextCursor: ... }`). This is the fourth breaking change to this endpoint in the same slice; renamed now rather than later, while the client is already being regenerated for the other three.

Each of these required `bun run codegen`, with `tools/codegen/openapi.json` and `clients/typescript/` regenerated and committed, or CI's `codegen-drift` job fails the pull request.

## Consequences

The query surface closes the last item the ROADMAP had assigned to Slice 4 as a whole and the id-validation gap Slice 1 deliberately deferred. `GET /v1/entities` and the paged, sorted, filtered `GET /v1/definitions` are both real, shippable capabilities rather than scaffolding.

The definitions catalog's central safety property — an entity keeps running the definition version it was created against for its whole life — depends on filters composing correctly with the group-max join, which is exactly the property the filter-placement fact above exists to pin.

## Open edges

- **One index per listing, not one per filter.** See "Known limits" above.
- **ASCII-only name matching**, agreeing by construction under `COLLATE "C"` but not specified or tested beyond ASCII.
- **No total count.**
- **Definitions paging has no stable snapshot in a stronger sense than entities paging** — an id can be skipped or duplicated across pages when a new version publishes mid-walk, not merely a new row arriving late. See "Two distinct snapshot limits" above.
- **`EntityStatus` is stored ordinally on both providers**, inherited from before this slice and now load-bearing because of the new `status` filter. See above.
- **Provider ordering parity holds for equal stored `CreatedUtc` values, not equal written ones**, because of Mongo's millisecond truncation versus Postgres's microsecond precision. See above.
- **`assignee` remains unimplemented**, cut rather than faked. See above.
- **`EntityInstance.ClosedAt` remains `DateTimeOffset?`** against the rest of the codebase's UTC-`DateTime` convention — noted in the design spec, not touched here, unrelated to querying.
- **The entity point read still returns `Data` as `JsonElement?`**, generating as `void | null` in the TypeScript client — the list endpoint's `EntitySummaryResponse` deliberately does not inherit this, since it drops `Data` entirely, but the point read is unchanged.

## Enforced by

`EntityQueryContractTests`, run as `PostgresEntityQueryTests` and `MongoEntityQueryTests` (plus `InMemoryEntityQueryTests`'s standalone equivalent facts), is the shared port proof. Five facts carry the slice, each mutation-checked — the mechanism deleted and the fact confirmed red, then restored and confirmed green:

- A full keyset walk at `limit=3` equals an unpaged read, concatenated with no duplicate and no omission. Goes red if the keyset predicate uses `<=` instead of `<`, or drops the `Id` tiebreak.
- Several entities sharing one `CreatedUtc` to the tick, spanning a page boundary, do not break the walk — the fact that actually proves the composite cursor, since a single-field cursor passes the full-walk fact above and fails this one.
- `Id_ordering_is_byte_order_not_locale_order` (and its in-memory mirror `Id_sort_is_ordinal`) proves provider ordering agreement using the case-based `"a"`/`"B"`/`"b"` fixture described above, not the punctuation-based fixture that preceded it.
- A cursor minted under one filter set is rejected with `400` against a different filter set.
- A `limit` above the maximum is a `400`, not a silent clamp.

`DefinitionStoreContractTests` grows the equivalent facts for the catalog, including `Id_sort_is_byte_order_on_every_provider` (the correctly-fixtured version from the start), `A_wildcard_in_the_name_filter_is_matched_literally`, and `List_returns_the_latest_ACTIVE_version_when_a_newer_version_is_deprecated` — the filter-placement fact, mutation-checked by moving the filter outside the grouped subquery and confirming it goes red on both providers.

`CursorCodecTests` proves the cursor codec standalone with no database: round-trip, filter-hash mismatch rejection, malformed-cursor rejection as `400`, and `Encoding_is_url_safe_and_round_trips_at_every_padding_length` — the corrected property-based url-safety fact with its self-checking tripwire, replacing the single-fixture version that passed against an untransformed encoder.

`EfModelDriftGate`, via `StatechartModelDriftTests`, proves the new `(created_utc, id)` index on `entities` is present in the applied migration — load-bearing because EF Core emits no SQL naming an index, a unique constraint, a check constraint, a default value, or a max length, so a migration that silently dropped one of those would leave every other test green. `DefinitionsModelDriftTests` proves the `(Id, Version)` composite key on `DefinitionsDbContext` is present in the applied migration, which is load-bearing for the group-max join's correctness. The gate does NOT prove the `COLLATE "C"` column collation: it diffs the live model against the migration snapshot, so removing `UseCollation("C")` and regenerating the migration leaves the gate green, which is exactly what Task 4's mutation check demonstrated. The collation is instead defended by `Id_ordering_is_byte_order_not_locale_order` (entities) and `Id_sort_is_byte_order_on_every_provider` (definitions), the fixtures described above. `(created_utc, id)` also exists only on the `entities` table — `DefinitionsDbContext` carries no index beyond its `(Id, Version)` primary key, on either provider, so the definitions listing's default `createdUtc DESC, id ASC` order runs unindexed, bounded by the group-max scan already present rather than by any dedicated index. This is a note, not a defect, but it means this ADR must not be read as implying a `(created_utc, id)` index exists on `definitions`.

`OpenApiDocumentTests` gained a declared-status fact for `ListEntitiesEndpoint`, following the pattern ADR-0033 established for `SubmitCommandEndpoint` and `CreateEntityEndpoint`.
