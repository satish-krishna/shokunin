using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Persistence.EntityFramework;

namespace Shokunin.Modules.Workflows.Persistence.Postgres;

/// <summary>Writes <see cref="TriageDecision"/> rows into the "triage_decisions" table of the SAME
/// <see cref="StatechartDbContext"/>/database the EF/Postgres adapter's entity store persists to
/// (ADR-0021's "one store for all data") -- this store never opens its own connection, it binds to
/// the shared <see cref="StatechartDbContext"/> the composition root registers.</summary>
/// <remarks>Public rather than internal: <c>TriageDecisionStoreContractTests</c>' Postgres subclass
/// (a separate test assembly) constructs this type directly against a fixture-provided
/// <see cref="StatechartDbContext"/>, without going through DI.</remarks>
public sealed class PgTriageDecisionStore(StatechartDbContext db) : ITriageDecisionStore
{
    public async Task Save(TriageDecision record, CancellationToken ct)
    {
        db.TriageDecisions.Add(new TriageDecisionRow
        {
            Id = record.Id,
            Severity = record.Severity,
            RecommendedAction = record.RecommendedAction,
            Decision = record.Decision,
            CreatedUtc = record.CreatedUtc,
        });

        await db.SaveChangesAsync(ct);
    }

    // Explicit CreatedUtc ordering -- the store owns "in order" (per the swapping-providers
    // findings), not incidental DB return order. MongoTriageDecisionStore.All sorts the same way,
    // so both providers satisfy TriageDecisionStoreContractTests' ordering fact identically.
    public async Task<IReadOnlyList<TriageDecision>> All(CancellationToken ct)
    {
        var rows = await db.TriageDecisions
            .OrderBy(r => r.CreatedUtc)
            .ToListAsync(ct);

        return rows.Select(r => new TriageDecision
        {
            Id = r.Id,
            Severity = r.Severity,
            RecommendedAction = r.RecommendedAction,
            Decision = r.Decision,
            CreatedUtc = r.CreatedUtc,
        }).ToList();
    }
}
