using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.Sqlite;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Definitions.Persistence.Sqlite;

/// <summary>
/// SQLite implementation of <see cref="IDefinitionStore"/>, behaviorally identical to
/// <c>PgDefinitionStore</c>, <c>MongoDefinitionStore</c>, and <c>FileSystemDefinitionStore</c> and
/// verified against the shared <c>DefinitionStoreContractTests</c> suite.
/// </summary>
public sealed class SqliteDefinitionStore(
    SqliteDefinitionsDbContext db,
    ILogger<SqliteDefinitionStore> logger)
    : IDefinitionStore
{
    private const int PublishAttempts = 12;

    private static readonly SqliteUniqueViolationClassifier Violations = new();

    public async Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        var hash = DefinitionContentHash.Of(draft.Text);
        var kind = draft.Kind.ToString();
        var active = DefinitionStatus.Active.ToString();

        for (var attempt = 0; attempt < PublishAttempts; attempt++)
        {
            var latest = await db.Definitions
                .AsNoTracking()
                .Where(r => r.Id == draft.Id)
                .OrderByDescending(r => r.Version)
                .FirstOrDefaultAsync(ct);

            // Yield between reading the head and inserting the next version so concurrent publishes
            // interleave their read and write phases the same way async network DB drivers do, even
            // though Microsoft.Data.Sqlite executes reads synchronously on the calling thread.
            await Task.Yield();

            if (latest is not null && latest.Status == active && latest.Kind == kind && latest.ContentHash == hash)
            {
                return new PublishOutcome(ToRecord(latest), Created: false);
            }

            var row = new SqliteDefinitionRow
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
                db.Entry(row).State = EntityState.Detached;
                return new PublishOutcome(ToRecord(row), Created: true);
            }
            catch (Exception ex) when (Violations.IsUniqueViolation(ex))
            {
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

    public async Task<DefinitionPage> List(DefinitionQuery query, CancellationToken ct)
    {
        var kind = query.Kind?.ToString();
        var active = DefinitionStatus.Active.ToString();

        var pattern = string.IsNullOrWhiteSpace(query.Name)
            ? null
            : "%" + query.Name.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

        var heads =
            from x in db.Definitions.AsNoTracking()
            where (kind == null || x.Kind == kind)
                  && (query.IncludeDeprecated || x.Status == active)
                  && (pattern == null || EF.Functions.Like(x.Id, pattern, "\\"))
            group x by x.Id into g
            select new { Id = g.Key, V = g.Max(x => x.Version) };

        var joined =
            from r in db.Definitions.AsNoTracking()
            join m in heads on new { r.Id, V = r.Version } equals new { m.Id, m.V }
            select r;

        joined = ApplyKeyset(joined, query);
        joined = ApplyOrder(joined, query);

        var rows = await joined.Take(query.Limit + 1).ToListAsync(ct);

        var hasMore = rows.Count > query.Limit;
        var items = (hasMore ? rows.Take(query.Limit) : rows).Select(ToSummary).ToList();
        var next = hasMore && items.Count > 0 ? new DefinitionKey(items[^1].CreatedUtc, items[^1].Id) : null;

        return new DefinitionPage(items, next);
    }

    private static IQueryable<SqliteDefinitionRow> ApplyKeyset(IQueryable<SqliteDefinitionRow> rows, DefinitionQuery q)
    {
        if (q.After is null) return rows;

        var c = q.After.CreatedUtc;
        var i = q.After.Id;

        return (q.Sort, q.Order) switch
        {
            (DefinitionSort.CreatedUtc, SortOrder.Desc) => rows.Where(
                r => r.CreatedUtc < c || (r.CreatedUtc == c && string.Compare(r.Id, i) > 0)),
            (DefinitionSort.CreatedUtc, SortOrder.Asc) => rows.Where(
                r => r.CreatedUtc > c || (r.CreatedUtc == c && string.Compare(r.Id, i) > 0)),
            (DefinitionSort.Id, SortOrder.Desc) => rows.Where(r => string.Compare(r.Id, i) < 0),
            _ => rows.Where(r => string.Compare(r.Id, i) > 0),
        };
    }

    private static IQueryable<SqliteDefinitionRow> ApplyOrder(IQueryable<SqliteDefinitionRow> rows, DefinitionQuery q) =>
        (q.Sort, q.Order) switch
        {
            (DefinitionSort.CreatedUtc, SortOrder.Desc) => rows.OrderByDescending(r => r.CreatedUtc).ThenBy(r => r.Id),
            (DefinitionSort.CreatedUtc, SortOrder.Asc) => rows.OrderBy(r => r.CreatedUtc).ThenBy(r => r.Id),
            (DefinitionSort.Id, SortOrder.Desc) => rows.OrderByDescending(r => r.Id),
            _ => rows.OrderBy(r => r.Id),
        };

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

    private static DefinitionRecord ToRecord(SqliteDefinitionRow r) => new(
        r.Id,
        r.Version,
        Enum.Parse<DefinitionKind>(r.Kind),
        r.Text,
        r.ContentHash,
        Enum.Parse<DefinitionStatus>(r.Status),
        DateTime.SpecifyKind(r.CreatedUtc, DateTimeKind.Utc),
        r.CreatedBy);

    private static DefinitionSummary ToSummary(SqliteDefinitionRow r) => new(
        r.Id,
        r.Version,
        Enum.Parse<DefinitionKind>(r.Kind),
        r.ContentHash,
        Enum.Parse<DefinitionStatus>(r.Status),
        DateTime.SpecifyKind(r.CreatedUtc, DateTimeKind.Utc),
        r.CreatedBy);
}
