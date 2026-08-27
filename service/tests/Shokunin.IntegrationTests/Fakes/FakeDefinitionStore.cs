using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.IntegrationTests.Fakes;

/// <summary>An in-memory IDefinitionStore for the DefinitionPublisher unit tests, which are about
/// validation and delegation, not about storage. The real arbitration behavior is proven against real
/// backends by DefinitionStoreContractTests; this fake deliberately does NOT try to reproduce it.</summary>
public sealed class FakeDefinitionStore : IDefinitionStore
{
    private readonly List<DefinitionRecord> _records = new();

    public int PublishCallCount { get; private set; }

    public Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        PublishCallCount++;

        var latest = _records.Where(r => r.Id == draft.Id).OrderByDescending(r => r.Version).FirstOrDefault();
        var hash = DefinitionContentHash.Of(draft.Text);

        // Status included for the same reason both real stores include it: an idempotency match against
        // a DEPRECATED head would write nothing and leave the definition unreadable forever.
        if (latest is not null
            && latest.Status == DefinitionStatus.Active
            && latest.Kind == draft.Kind
            && latest.ContentHash == hash)
        {
            return Task.FromResult(Result<PublishOutcome>.Success(new PublishOutcome(latest, Created: false)));
        }

        var record = new DefinitionRecord(
            draft.Id,
            (latest?.Version ?? 0) + 1,
            draft.Kind,
            draft.Text,
            hash,
            DefinitionStatus.Active,
            DateTime.UtcNow,
            draft.CreatedBy);

        _records.Add(record);
        return Task.FromResult(Result<PublishOutcome>.Success(new PublishOutcome(record, Created: true)));
    }

    public Task<DefinitionPage> List(DefinitionQuery query, CancellationToken ct)
    {
        var latestPerId = _records
            .Where(r => query.Kind is null || r.Kind == query.Kind)
            .Where(r => query.IncludeDeprecated || r.Status == DefinitionStatus.Active)
            .Where(r => query.Name is null || r.Id.Contains(query.Name, StringComparison.OrdinalIgnoreCase))
            .GroupBy(r => r.Id)
            .Select(g => g.OrderByDescending(r => r.Version).First());

        var ordered = Order(latestPerId, query);
        var page = After(ordered, query).Take(query.Limit + 1).ToList();

        // Limit + 1 is how "is there a next page" is answered without a second count query, matching
        // both real stores -- a fake that disagreed with the adapters about ordering or paging would let
        // a real defect through.
        var hasMore = page.Count > query.Limit;
        var records = hasMore ? page.Take(query.Limit).ToList() : page;
        var items = records
            .Select(r => new DefinitionSummary(
                r.Id, r.Version, r.Kind, r.ContentHash, r.Status, r.CreatedUtc, r.CreatedBy))
            .ToList();
        var next = hasMore && items.Count > 0 ? new DefinitionKey(items[^1].CreatedUtc, items[^1].Id) : null;

        return Task.FromResult(new DefinitionPage(items, next));
    }

    // Ordinal ordering, matching both real stores -- COLLATE "C" on Postgres and Mongo's binary string
    // ordering both reduce to ordinal, so this fake would let a locale-dependent regression through if
    // it ordered any other way.
    private static IEnumerable<DefinitionRecord> Order(IEnumerable<DefinitionRecord> source, DefinitionQuery q) =>
        (q.Sort, q.Order) switch
        {
            (DefinitionSort.CreatedUtc, SortOrder.Desc) => source
                .OrderByDescending(r => r.CreatedUtc)
                .ThenBy(r => r.Id, StringComparer.Ordinal),
            (DefinitionSort.CreatedUtc, SortOrder.Asc) => source
                .OrderBy(r => r.CreatedUtc)
                .ThenBy(r => r.Id, StringComparer.Ordinal),
            (DefinitionSort.Id, SortOrder.Desc) => source
                .OrderByDescending(r => r.Id, StringComparer.Ordinal),
            _ => source.OrderBy(r => r.Id, StringComparer.Ordinal),
        };

    private static IEnumerable<DefinitionRecord> After(IEnumerable<DefinitionRecord> source, DefinitionQuery q)
    {
        if (q.After is null) return source;

        var c = q.After.CreatedUtc;
        var i = q.After.Id;

        return (q.Sort, q.Order) switch
        {
            (DefinitionSort.CreatedUtc, SortOrder.Desc) => source.Where(
                r => r.CreatedUtc < c || (r.CreatedUtc == c && StringComparer.Ordinal.Compare(r.Id, i) > 0)),
            (DefinitionSort.CreatedUtc, SortOrder.Asc) => source.Where(
                r => r.CreatedUtc > c || (r.CreatedUtc == c && StringComparer.Ordinal.Compare(r.Id, i) > 0)),
            (DefinitionSort.Id, SortOrder.Desc) => source.Where(
                r => StringComparer.Ordinal.Compare(r.Id, i) < 0),
            _ => source.Where(r => StringComparer.Ordinal.Compare(r.Id, i) > 0),
        };
    }

    public Task<Result<DefinitionRecord>> Latest(string id, CancellationToken ct)
    {
        var record = _records
            .Where(r => r.Id == id && r.Status == DefinitionStatus.Active)
            .OrderByDescending(r => r.Version)
            .FirstOrDefault();

        return Task.FromResult(record is null
            ? Result<DefinitionRecord>.Failure(Error.NotFound($"definition {id} not found"))
            : Result<DefinitionRecord>.Success(record));
    }

    public Task<Result<DefinitionRecord>> Get(string id, int version, CancellationToken ct)
    {
        var record = _records.FirstOrDefault(r => r.Id == id && r.Version == version);

        return Task.FromResult(record is null
            ? Result<DefinitionRecord>.Failure(Error.NotFound($"definition {id} version {version} not found"))
            : Result<DefinitionRecord>.Success(record));
    }

    public Task<Result<Unit>> Deprecate(string id, int version, CancellationToken ct)
    {
        var index = _records.FindIndex(r => r.Id == id && r.Version == version);
        if (index < 0)
        {
            return Task.FromResult(Result<Unit>.Failure(
                Error.NotFound($"definition {id} version {version} not found")));
        }

        _records[index] = _records[index] with { Status = DefinitionStatus.Deprecated };
        return Task.FromResult(Result<Unit>.Success(Unit.Value));
    }
}
