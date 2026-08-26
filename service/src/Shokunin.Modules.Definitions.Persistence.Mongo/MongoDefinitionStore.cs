using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.Mongo;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// The Mongo half of the catalog, behaviorally identical to PgDefinitionStore and proven so by the
/// shared DefinitionStoreContractTests suite. Version assignment is arbitrated by the unique
/// (definitionId, version) index, never by a pre-check.
/// </summary>
/// <remarks>
/// <para>Public rather than internal: the contract-test subclass constructs this type directly from a
/// separate test assembly, without going through DI.</para>
/// <para>
/// The retry budget matches PgDefinitionStore's, and for the reason recorded there: N simultaneous
/// publishers of one id can, in the worst interleaving, cost the last of them N attempts, so a budget
/// below the realistic collision count turns ordinary contention into a Conflict the caller did nothing
/// to deserve. Both stores keep the same number because the shared contract suite holds them to the
/// same behavior under the same concurrency.
/// </para>
/// </remarks>
public sealed class MongoDefinitionStore : IDefinitionStore
{
    private const int PublishAttempts = 8;

    private readonly IMongoCollection<DefinitionDocument> _collection;
    private readonly ILogger<MongoDefinitionStore> _logger;

    public MongoDefinitionStore(IMongoDatabase database, ILogger<MongoDefinitionStore> logger)
    {
        _collection = database.GetCollection<DefinitionDocument>("definitions");
        _logger = logger;
    }

    public async Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        var hash = DefinitionContentHash.Of(draft.Text);
        var kind = draft.Kind.ToString();
        var active = DefinitionStatus.Active.ToString();

        for (var attempt = 0; attempt < PublishAttempts; attempt++)
        {
            // activeOnly: false is deliberate: version assignment has to see a deprecated head to know
            // the next number. Only the idempotency short-circuit below requires Active.
            var latest = await LatestDocument(draft.Id, activeOnly: false, ct);

            if (latest is not null && latest.Status == active && latest.Kind == kind && latest.ContentHash == hash)
            {
                return new PublishOutcome(ToRecord(latest), Created: false);
            }

            var version = (latest?.Version ?? 0) + 1;
            var document = new DefinitionDocument
            {
                Id = DefinitionDocument.KeyFor(draft.Id, version),
                DefinitionId = draft.Id,
                Version = version,
                Kind = kind,
                Text = draft.Text,
                ContentHash = hash,
                Status = DefinitionStatus.Active.ToString(),
                CreatedUtc = DateTime.UtcNow,
                CreatedBy = draft.CreatedBy,
            };

            try
            {
                await _collection.InsertOneAsync(document, cancellationToken: ct);
                return new PublishOutcome(ToRecord(document), Created: true);
            }
            catch (Exception ex) when (MongoDuplicateKeyClassifier.IsDuplicateKey(ex))
            {
                // Another publisher took this version; recompute from a fresh read. Debug, not warning:
                // losing a version race is the design working, not a fault. It is logged at all because
                // the Conflict below otherwise reports a budget exhausted with no record of how many
                // collisions preceded it, or whether any occurred.
                _logger.LogDebug(
                    DefinitionStoreLog.VersionRaceLost,
                    ex,
                    "Definition {DefinitionId} lost version {Version} to a concurrent publish on attempt {Attempt} of {Attempts}; recomputing",
                    draft.Id,
                    version,
                    attempt + 1,
                    PublishAttempts);
            }
        }

        return Error.Conflict(
            $"definition {draft.Id} could not be versioned after {PublishAttempts} attempts under concurrent publishes");
    }

    public async Task<DefinitionPage> List(DefinitionQuery query, CancellationToken ct)
    {
        var builder = Builders<DefinitionDocument>.Filter;
        var filter = builder.Empty;

        if (query.Kind is not null)
        {
            filter &= builder.Eq(d => d.Kind, query.Kind.Value.ToString());
        }

        if (!query.IncludeDeprecated)
        {
            filter &= builder.Eq(d => d.Status, DefinitionStatus.Active.ToString());
        }

        if (!string.IsNullOrWhiteSpace(query.Name))
        {
            // Regex.Escape for the same reason Postgres needs LIKE escaping: an unescaped '.' or '*'
            // in a caller's filter would match far more than they asked for.
            filter &= builder.Regex(
                d => d.DefinitionId,
                new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(query.Name), "i"));
        }

        // Latest version per id, computed server-side, matching PgDefinitionStore's group-max join.
        // No collation is set on this aggregation: Mongo compares strings binary by default, which is
        // what keeps both sorts byte-ordered and therefore identical to the StringComparer.Ordinal sort
        // this replaces.
        var latest = _collection.Aggregate()
            .Match(filter)
            .SortBy(d => d.DefinitionId).ThenByDescending(d => d.Version)
            .Group(d => d.DefinitionId, g => new { Id = g.Key, Doc = g.First() })
            .ReplaceRoot(x => x.Doc);

        if (query.After is not null)
        {
            latest = latest.Match(Keyset(builder, query));
        }

        // The sort here is load-bearing, not redundant: $group does not preserve input order, so the
        // ordering the caller asked for must be re-established after the grouping. Limit + 1 answers
        // "is there a next page" without a second count query.
        var documents = await latest
            .Sort(Sort(query))
            .Limit(query.Limit + 1)
            .ToListAsync(ct);

        var hasMore = documents.Count > query.Limit;
        var items = (hasMore ? documents.Take(query.Limit) : documents).Select(ToSummary).ToList();
        var next = hasMore && items.Count > 0 ? new DefinitionKey(items[^1].CreatedUtc, items[^1].Id) : null;

        return new DefinitionPage(items, next);
    }

    // Mirrors MongoEntityQuery's Keyset exactly in shape. Written in expanded form
    // (a < b OR (a == b AND c > d)) so this adapter reads side by side with PgDefinitionStore's. The Id
    // tiebreak is ascending in BOTH CreatedUtc directions -- ties are always broken ascending.
    private static FilterDefinition<DefinitionDocument> Keyset(
        FilterDefinitionBuilder<DefinitionDocument> b, DefinitionQuery q)
    {
        var c = q.After!.CreatedUtc;
        var i = q.After.Id;

        return (q.Sort, q.Order) switch
        {
            (DefinitionSort.CreatedUtc, SortOrder.Desc) => b.Or(
                b.Lt(d => d.CreatedUtc, c),
                b.And(b.Eq(d => d.CreatedUtc, c), b.Gt(d => d.DefinitionId, i))),
            (DefinitionSort.CreatedUtc, SortOrder.Asc) => b.Or(
                b.Gt(d => d.CreatedUtc, c),
                b.And(b.Eq(d => d.CreatedUtc, c), b.Gt(d => d.DefinitionId, i))),
            (DefinitionSort.Id, SortOrder.Desc) => b.Lt(d => d.DefinitionId, i),
            _ => b.Gt(d => d.DefinitionId, i),
        };
    }

    private static SortDefinition<DefinitionDocument> Sort(DefinitionQuery q)
    {
        var s = Builders<DefinitionDocument>.Sort;
        return (q.Sort, q.Order) switch
        {
            (DefinitionSort.CreatedUtc, SortOrder.Desc) =>
                s.Descending(d => d.CreatedUtc).Ascending(d => d.DefinitionId),
            (DefinitionSort.CreatedUtc, SortOrder.Asc) =>
                s.Ascending(d => d.CreatedUtc).Ascending(d => d.DefinitionId),
            (DefinitionSort.Id, SortOrder.Desc) => s.Descending(d => d.DefinitionId),
            _ => s.Ascending(d => d.DefinitionId),
        };
    }

    public async Task<Result<DefinitionRecord>> Latest(string id, CancellationToken ct)
    {
        var document = await LatestDocument(id, activeOnly: true, ct);
        return document is null ? Error.NotFound($"definition {id} not found") : ToRecord(document);
    }

    public async Task<Result<DefinitionRecord>> Get(string id, int version, CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(
            Builders<DefinitionDocument>.Filter.Eq(d => d.Id, DefinitionDocument.KeyFor(id, version)),
            cancellationToken: ct);
        var document = await cursor.FirstOrDefaultAsync(ct);

        return document is null
            ? Error.NotFound($"definition {id} version {version} not found")
            : ToRecord(document);
    }

    public async Task<Result<Unit>> Deprecate(string id, int version, CancellationToken ct)
    {
        var result = await _collection.UpdateOneAsync(
            Builders<DefinitionDocument>.Filter.Eq(d => d.Id, DefinitionDocument.KeyFor(id, version)),
            Builders<DefinitionDocument>.Update.Set(d => d.Status, DefinitionStatus.Deprecated.ToString()),
            cancellationToken: ct);

        // MatchedCount, not ModifiedCount: deprecating an already-deprecated version modifies nothing
        // and must still succeed, because DELETE is idempotent.
        return result.MatchedCount == 0
            ? Error.NotFound($"definition {id} version {version} not found")
            : Unit.Value;
    }

    private async Task<DefinitionDocument?> LatestDocument(string id, bool activeOnly, CancellationToken ct)
    {
        var builder = Builders<DefinitionDocument>.Filter;
        var filter = builder.Eq(d => d.DefinitionId, id);
        if (activeOnly)
        {
            filter &= builder.Eq(d => d.Status, DefinitionStatus.Active.ToString());
        }

        var cursor = await _collection.FindAsync(
            filter,
            new FindOptions<DefinitionDocument>
            {
                Sort = Builders<DefinitionDocument>.Sort.Descending(d => d.Version),
                Limit = 1,
            },
            ct);

        return await cursor.FirstOrDefaultAsync(ct);
    }

    private static DefinitionRecord ToRecord(DefinitionDocument d) => new(
        d.DefinitionId,
        d.Version,
        Enum.Parse<DefinitionKind>(d.Kind),
        d.Text,
        d.ContentHash,
        Enum.Parse<DefinitionStatus>(d.Status),
        DateTime.SpecifyKind(d.CreatedUtc, DateTimeKind.Utc),
        d.CreatedBy);

    private static DefinitionSummary ToSummary(DefinitionDocument d) => new(
        d.DefinitionId,
        d.Version,
        Enum.Parse<DefinitionKind>(d.Kind),
        d.ContentHash,
        Enum.Parse<DefinitionStatus>(d.Status),
        DateTime.SpecifyKind(d.CreatedUtc, DateTimeKind.Utc),
        d.CreatedBy);
}
