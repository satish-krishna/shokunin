using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Contracts;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Definitions;

/// <summary>Implements the cross-module surface over the module's own domain service and port. The
/// translation is deliberate rather than incidental: it is what keeps DefinitionKind, DefinitionStatus,
/// Result, and Error out of every other module's compile-time graph.</summary>
internal sealed class DefinitionCatalogAdapter(DefinitionPublisher publisher, IDefinitionStore store)
    : IDefinitionCatalog
{
    public async Task<CatalogEntry> PublishAndRead(string id, string kind, string text, CancellationToken ct)
    {
        if (!Enum.TryParse<DefinitionKind>(kind, ignoreCase: true, out var parsed)
            || !Enum.IsDefined(parsed))
        {
            throw new InvalidOperationException(
                $"Unknown definition kind '{kind}'; expected 'Workflow' or 'Statechart'.");
        }

        var result = await publisher.Publish(new DefinitionDraft(id, parsed, text, "svc:seeder"), ct);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(
                $"Publishing definition '{id}' failed: {result.Error!.Message}");
        }

        // Created is deliberately ignored here: a seeder wants the current version, and whether this
        // boot minted it or an earlier one did is exactly the difference it must not care about.
        var record = result.Value!.Record;
        return new CatalogEntry(record.Id, record.Version, record.Kind.ToString(), record.Text);
    }

    public async Task<CatalogEntry?> Read(string id, int? version, CancellationToken ct)
    {
        var detail = await ReadDetail(id, version, ct);
        return detail is null
            ? null
            : new CatalogEntry(detail.Id, detail.Version, detail.Kind, detail.Text);
    }

    public async Task<CatalogRecordDetail?> ReadDetail(string id, int? version, CancellationToken ct)
    {
        // Latest for a null version, Get for an explicit one: the two are not the same query. Latest
        // excludes deprecated versions, Get does not, which is what keeps a pinned entity resolving
        // after its version is deprecated (ADR-0031).
        var result = version is null
            ? await store.Latest(id, ct)
            : await store.Get(id, version.Value, ct);

        if (!result.IsSuccess || result.Value is null)
        {
            return null;
        }

        var record = result.Value;
        return new CatalogRecordDetail(
            record.Id,
            record.Version,
            record.Kind.ToString(),
            record.Text,
            record.ContentHash,
            record.Status.ToString(),
            record.CreatedUtc,
            record.CreatedBy);
    }

    public async Task<CatalogPage> List(CatalogListQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        DefinitionKind? parsedKind = null;
        if (!string.IsNullOrWhiteSpace(query.Kind))
        {
            if (!Enum.TryParse<DefinitionKind>(query.Kind, ignoreCase: true, out var kind)
                || !Enum.IsDefined(kind))
            {
                throw new InvalidOperationException(
                    $"Unknown definition kind '{query.Kind}'; expected 'Workflow' or 'Statechart'.");
            }

            parsedKind = kind;
        }

        var after = query.After is null ? null : new DefinitionKey(query.After.CreatedUtc, query.After.Id);
        var page = await store.List(
            new DefinitionQuery(
                Kind: parsedKind,
                IncludeDeprecated: query.IncludeDeprecated,
                Name: string.IsNullOrWhiteSpace(query.Name) ? null : query.Name,
                Sort: DefinitionSort.Id,
                Order: SortOrder.Asc,
                After: after,
                Limit: query.Limit),
            ct);

        return new CatalogPage(
            page.Items.Select(s => new CatalogSummary(
                s.Id,
                s.Version,
                s.Kind.ToString(),
                s.ContentHash,
                s.Status.ToString(),
                s.CreatedUtc,
                s.CreatedBy)).ToArray(),
            page.Next is null ? null : new CatalogKey(page.Next.CreatedUtc, page.Next.Id));
    }
}
