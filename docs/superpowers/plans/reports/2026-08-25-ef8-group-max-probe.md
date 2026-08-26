# Probe — does the group-max "latest per id" join translate on EF Core 8?

- Date: 2026-08-25
- For: Slice 4 query surface (`docs/superpowers/specs/2026-08-25-query-surface-design.md`)
- Verdict: yes. No raw SQL is needed. The design's "translatable join, not raw SQL" decision stands.

## The question

`PgDefinitionStore.List` folds latest-per-id in application memory, and its comment correctly notes that `DISTINCT ON` has no LINQ shape on EF Core 8. The ROADMAP concluded from that the fix requires raw SQL. Raw SQL is invisible to `EfModelDriftGate` and to every compile-time check in this repository, so it was worth five minutes to find out whether a group-max join translates instead — before the design committed to it as a plan step.

## Method

A throwaway xUnit fact built the query against the real `DefinitionsDbContext` with `UseNpgsql`, then called `ToQueryString()`. That method throws when a query cannot be translated, so the probe needs no database connection and no data. The probe file was deleted after the run; this report is its output.

## Result

The full shape — filters, group-max join, composite keyset predicate, ordering, and limit — translates to a single statement with everything pushed down.

```sql
SELECT d."Id", d."Version", d."ContentHash", d."CreatedBy", d."CreatedUtc", d."Kind", d."Status", d."Text"
FROM definitions AS d
INNER JOIN (
    SELECT d0."Id", max(d0."Version") AS "V"
    FROM definitions AS d0
    WHERE d0."Kind" = 'Statechart' AND d0."Status" = 'Active'
    GROUP BY d0."Id"
) AS t ON d."Id" = t."Id" AND d."Version" = t."V"
WHERE d."Kind" = 'Statechart' AND d."Status" = 'Active' AND (d."CreatedUtc" < @__afterCreated_0 OR (d."CreatedUtc" = @__afterCreated_0 AND d."Id" > 'some-id'))
ORDER BY d."CreatedUtc" DESC, d."Id"
LIMIT @__p_1
```

`EF.Functions.ILike(r.Id, pattern)` translates to `d."Id" ILIKE '%kata%'` as expected, confirming the name filter needs no raw SQL either.

## The one correction the probe produced

The probe reused a single filtered `IQueryable` for both sides of the join, and the generated SQL shows the filter predicates duplicated — once inside the grouped subquery and again in the outer `WHERE`. This is redundant rather than wrong: `(Id, Version)` is the primary key, so joining on it selects exactly the row the subquery already qualified, and the outer predicate can never exclude a row the join admitted.

The implementation should use the unfiltered `db.Definitions` for the outer side and the filtered queryable only inside the subquery. Correct either way; one produces a plan a reader can follow.

## What the probe did not establish

It proves translation, not performance. No `EXPLAIN` was run and no table was populated. The design's own "Correction to an inherited claim about scan cost" section still stands: the grouped subquery walks the whole `(Id, Version)` index, and moving the fold into the database removes the materialization and the network transfer, not the index walk.
