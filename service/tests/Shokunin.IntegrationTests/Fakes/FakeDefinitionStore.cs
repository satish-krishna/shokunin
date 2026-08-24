using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;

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

    public Task<IReadOnlyList<DefinitionSummary>> List(DefinitionQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DefinitionSummary>>(_records
            .Where(r => query.Kind is null || r.Kind == query.Kind)
            .Where(r => query.IncludeDeprecated || r.Status == DefinitionStatus.Active)
            .GroupBy(r => r.Id)
            .Select(g => g.OrderByDescending(r => r.Version).First())
            .OrderBy(r => r.Id, StringComparer.Ordinal)
            .Select(r => new DefinitionSummary(
                r.Id, r.Version, r.Kind, r.ContentHash, r.Status, r.CreatedUtc, r.CreatedBy))
            .ToList());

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
