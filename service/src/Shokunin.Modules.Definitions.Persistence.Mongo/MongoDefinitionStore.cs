using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// The Mongo half of the catalog, behaviorally identical to PgDefinitionStore and proven so by the
/// shared DefinitionStoreContractTests suite. Version assignment is arbitrated by the unique
/// (definitionId, version) index, never by a pre-check.
/// </summary>
/// <remarks>Public rather than internal: the contract-test subclass constructs this type directly from
/// a separate test assembly, without going through DI.</remarks>
public sealed class MongoDefinitionStore : IDefinitionStore
{
    private const int PublishAttempts = 3;

    private readonly IMongoCollection<DefinitionDocument> _collection;

    public MongoDefinitionStore(IMongoDatabase database)
    {
        _collection = database.GetCollection<DefinitionDocument>("definitions");
    }

    public async Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        var hash = DefinitionContentHash.Of(draft.Text);
        var kind = draft.Kind.ToString();

        for (var attempt = 0; attempt < PublishAttempts; attempt++)
        {
            var latest = await LatestDocument(draft.Id, activeOnly: false, ct);

            if (latest is not null && latest.Kind == kind && latest.ContentHash == hash)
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
                // Another publisher took this version. Recompute from a fresh read.
            }
        }

        return Error.Conflict(
            $"definition {draft.Id} could not be versioned after {PublishAttempts} attempts under concurrent publishes");
    }

    public async Task<IReadOnlyList<DefinitionSummary>> List(DefinitionQuery query, CancellationToken ct)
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

        var cursor = await _collection.FindAsync(filter, cancellationToken: ct);
        var documents = await cursor.ToListAsync(ct);

        // Collapsed to one row per id in memory, matching PgDefinitionStore. An aggregation pipeline
        // would do it server-side and would be the right call once paging exists; today it would be a
        // second idiom for a catalog small enough not to need one.
        return documents
            .GroupBy(d => d.DefinitionId)
            .Select(g => g.OrderByDescending(d => d.Version).First())
            .OrderBy(d => d.DefinitionId, StringComparer.Ordinal)
            .Select(ToSummary)
            .ToList();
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
