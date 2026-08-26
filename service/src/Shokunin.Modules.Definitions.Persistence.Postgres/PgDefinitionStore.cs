using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.Postgres;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Definitions.Persistence.Postgres;

/// <summary>
/// The Postgres half of the catalog. Version assignment is arbitrated by the composite (Id, Version)
/// key rather than by a pre-check: two concurrent publishes both read the same latest version and both
/// try to write max + 1, and the one that loses the race recomputes and retries.
/// </summary>
/// <remarks>
/// <para>
/// Public rather than internal: the contract-test subclass lives in a separate test assembly and
/// constructs this type directly against a fixture-provided context, without going through DI — the
/// same reason PgTriageDecisionStore is public.
/// </para>
/// <para>
/// The retry budget is bounded, not unbounded. Under a genuine pile-up, an unbounded loop turns a
/// contention problem into a hang; a bounded budget absorbs realistic concurrency and then says
/// Conflict, which a caller can retry deliberately. The bound has to exceed the number of publishers
/// that can realistically collide on ONE id at once, because N simultaneous publishers can, in the
/// worst interleaving, cost the last of them N attempts: each retry re-reads, and every loser that
/// re-reads before the next winner commits computes the same next version again. A budget below that
/// turns ordinary contention into a Conflict the caller did nothing to deserve.
/// </para>
/// <para>
/// Reads use AsNoTracking and the failed row is detached before retrying. Without both, EF's identity
/// map hands back the stale row it already tracks and the second attempt re-sends the same rejected
/// INSERT, which turns the retry into a run of identical failures.
/// </para>
/// </remarks>
public sealed class PgDefinitionStore(DefinitionsDbContext db, ILogger<PgDefinitionStore> logger)
    : IDefinitionStore
{
    private const int PublishAttempts = 8;

    private static readonly NpgsqlUniqueViolationClassifier Violations = new();

    public async Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        var hash = DefinitionContentHash.Of(draft.Text);
        var kind = draft.Kind.ToString();
        var active = DefinitionStatus.Active.ToString();

        for (var attempt = 0; attempt < PublishAttempts; attempt++)
        {
            // Deliberately NOT filtered to Active: version assignment has to see a deprecated head to
            // know the next number. Only the idempotency short-circuit below requires Active.
            var latest = await db.Definitions
                .AsNoTracking()
                .Where(r => r.Id == draft.Id)
                .OrderByDescending(r => r.Version)
                .FirstOrDefaultAsync(ct);

            if (latest is not null && latest.Status == active && latest.Kind == kind && latest.ContentHash == hash)
            {
                return new PublishOutcome(ToRecord(latest), Created: false);
            }

            var row = new DefinitionRow
            {
                Id = draft.Id,
                Version = (latest?.Version ?? 0) + 1,
                Kind = kind,
                Text = draft.Text,
                ContentHash = hash,
                Status = DefinitionStatus.Active.ToString(),
                CreatedUtc = DateTime.UtcNow,
                CreatedBy = draft.CreatedBy,
            };

            db.Definitions.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
                return new PublishOutcome(ToRecord(row), Created: true);
            }
            catch (Exception ex) when (Violations.IsUniqueViolation(ex))
            {
                // Debug, not warning: losing a version race is the design working, not a fault. It is
                // logged at all because the Conflict below otherwise reports a budget exhausted with no
                // record of how many collisions preceded it, or whether any occurred.
                logger.LogDebug(
                    DefinitionStoreLog.VersionRaceLost,
                    ex,
                    "Definition {DefinitionId} lost version {Version} to a concurrent publish on attempt {Attempt} of {Attempts}; recomputing",
                    draft.Id,
                    row.Version,
                    attempt + 1,
                    PublishAttempts);
                db.Entry(row).State = EntityState.Detached;
            }
        }

        return Error.Conflict(
            $"definition {draft.Id} could not be versioned after {PublishAttempts} attempts under concurrent publishes");
    }

    public async Task<IReadOnlyList<DefinitionSummary>> List(DefinitionQuery query, CancellationToken ct)
    {
        var kind = query.Kind?.ToString();
        var active = DefinitionStatus.Active.ToString();

        // Latest version per id, computed in the database. DISTINCT ON has no LINQ shape on EF Core 8,
        // but a group-max join does translate -- to ONE statement with the GROUP BY, the ordering and
        // the limit all pushed down (see docs/superpowers/plans/reports/2026-08-25-ef8-group-max-probe.md
        // for the generated SQL). Raw SQL was the alternative and was rejected: it is invisible to
        // EfModelDriftGate and to every compile-time check in this repository.
        //
        // The filters live INSIDE the grouped subquery, which preserves the previous semantic exactly:
        // includeDeprecated=false yields the latest ACTIVE version even when a newer deprecated one
        // exists. The outer side is deliberately unfiltered -- (Id, Version) is the primary key, so the
        // join admits exactly the row the subquery already qualified, and repeating the predicates
        // outside would be redundant noise in the plan.
        var heads =
            from x in db.Definitions.AsNoTracking()
            where (kind == null || x.Kind == kind) && (query.IncludeDeprecated || x.Status == active)
            group x by x.Id into g
            select new { Id = g.Key, V = g.Max(x => x.Version) };

        // orderby r.Id runs against the C-collated column, which keeps this byte-ordered and therefore
        // identical to the StringComparer.Ordinal sort it replaces.
        var rows = await (
            from r in db.Definitions.AsNoTracking()
            join m in heads on new { r.Id, V = r.Version } equals new { m.Id, m.V }
            orderby r.Id
            select r).ToListAsync(ct);

        return rows.Select(ToSummary).ToList();
    }

    public async Task<Result<DefinitionRecord>> Latest(string id, CancellationToken ct)
    {
        var active = DefinitionStatus.Active.ToString();
        var row = await db.Definitions
            .AsNoTracking()
            .Where(r => r.Id == id && r.Status == active)
            .OrderByDescending(r => r.Version)
            .FirstOrDefaultAsync(ct);

        return row is null ? Error.NotFound($"definition {id} not found") : ToRecord(row);
    }

    public async Task<Result<DefinitionRecord>> Get(string id, int version, CancellationToken ct)
    {
        var row = await db.Definitions
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id && r.Version == version, ct);

        return row is null ? Error.NotFound($"definition {id} version {version} not found") : ToRecord(row);
    }

    public async Task<Result<Unit>> Deprecate(string id, int version, CancellationToken ct)
    {
        var row = await db.Definitions.FirstOrDefaultAsync(r => r.Id == id && r.Version == version, ct);
        if (row is null)
        {
            return Error.NotFound($"definition {id} version {version} not found");
        }

        row.Status = DefinitionStatus.Deprecated.ToString();
        await db.SaveChangesAsync(ct);
        return Unit.Value;
    }

    private static DefinitionRecord ToRecord(DefinitionRow r) => new(
        r.Id,
        r.Version,
        Enum.Parse<DefinitionKind>(r.Kind),
        r.Text,
        r.ContentHash,
        Enum.Parse<DefinitionStatus>(r.Status),
        DateTime.SpecifyKind(r.CreatedUtc, DateTimeKind.Utc),
        r.CreatedBy);

    private static DefinitionSummary ToSummary(DefinitionRow r) => new(
        r.Id,
        r.Version,
        Enum.Parse<DefinitionKind>(r.Kind),
        r.ContentHash,
        Enum.Parse<DefinitionStatus>(r.Status),
        DateTime.SpecifyKind(r.CreatedUtc, DateTimeKind.Utc),
        r.CreatedBy);
}
