using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Modules.Definitions.Contracts;

/// <summary>One version of one definition, as another module sees it. Deliberately narrower than
/// DefinitionRecord: deprecation status, content hash, publishing actor, and created timestamp are
/// catalog concerns and do not leak across the module boundary.</summary>
public sealed record CatalogEntry(string Id, int Version, string Kind, string Text);

/// <summary>One version of one definition with read-only metadata needed by discovery projections.</summary>
public sealed record CatalogRecordDetail(
    string Id,
    int Version,
    string Kind,
    string Text,
    string ContentHash,
    string Status,
    DateTime CreatedUtc,
    string? CreatedBy);

/// <summary>One listing row returned across the catalog's cross-module contract.</summary>
public sealed record CatalogSummary(
    string Id,
    int Version,
    string Kind,
    string ContentHash,
    string Status,
    DateTime CreatedUtc,
    string? CreatedBy);

/// <summary>Opaque keyset position across the catalog's cross-module contract.</summary>
public sealed record CatalogKey(DateTime CreatedUtc, string Id);

/// <summary>Read-only listing parameters for cross-module catalog queries (e.g. Discovery).</summary>
public sealed record CatalogListQuery(
    string? Kind = null,
    bool IncludeDeprecated = false,
    string? Name = null,
    CatalogKey? After = null,
    int Limit = 50);

/// <summary>One page of cross-module catalog summaries.</summary>
public sealed record CatalogPage(IReadOnlyList<CatalogSummary> Items, CatalogKey? Next);

/// <summary>
/// The catalog's cross-module surface. Keeps internal Definitions domain types (<c>DefinitionKind</c>,
/// <c>DefinitionStatus</c>, <c>IDefinitionStore</c>) behind the module boundary (SK0008).
/// </summary>
public interface IDefinitionCatalog
{
    /// <summary>Publishes the text and returns the version now current for that id — a new one if the
    /// content changed, the existing one if it did not. Throws when the definition does not load or the
    /// publish conflicts.</summary>
    Task<CatalogEntry> PublishAndRead(string id, string kind, string text, CancellationToken ct);

    /// <summary>
    /// One version of one definition, or null when it does not exist. A null <paramref name="version"/>
    /// resolves the latest ACTIVE version; an explicit version resolves that exact one, readable even
    /// when deprecated (ADR-0031).
    /// </summary>
    Task<CatalogEntry?> Read(string id, int? version, CancellationToken ct);

    /// <summary>
    /// Reads one definition version including status, content hash, and creation metadata for
    /// read-only discovery projections, or null if not found.
    /// </summary>
    Task<CatalogRecordDetail?> ReadDetail(string id, int? version, CancellationToken ct);

    /// <summary>
    /// Lists the latest version per definition id matching <paramref name="query"/> in ascending id
    /// order, inheriting store-level filtering (including future tenant isolation).
    /// </summary>
    Task<CatalogPage> List(CatalogListQuery query, CancellationToken ct);
}
