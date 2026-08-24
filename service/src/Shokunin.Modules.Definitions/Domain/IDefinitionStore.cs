using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>
/// The catalog's persistence port, shaped by what the module does rather than by what a query
/// language can express — deliberately not IRepository&lt;T&gt;.
/// </summary>
/// <remarks>
/// <para>
/// Publish owns version assignment, and it owns it because the STORE is the only place that can
/// arbitrate it. Two concurrent publishes for the same id both compute max + 1 and both try to write
/// the same version; a check-then-act guard in a caller races by construction. Each implementation
/// therefore writes against a unique (id, version) index and retries a bounded number of times on the
/// violation, which is why this method is on the port at all instead of being assembled from a Latest
/// and an Insert.
/// </para>
/// <para>
/// Immutability is structural: no member here mutates Text. Update means a new version; delete means
/// Deprecate.
/// </para>
/// </remarks>
public interface IDefinitionStore
{
    /// <summary>Assigns the next version and stores the draft (Created true), or returns the existing
    /// latest version unchanged when its Kind and ContentHash already match the draft's (Created false).
    /// Returns Error.Conflict when the bounded retry is exhausted.</summary>
    Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct);

    /// <summary>The latest version of each id matching the query, newest first by id. Deprecated
    /// versions are excluded unless the query asks for them.</summary>
    Task<IReadOnlyList<DefinitionSummary>> List(DefinitionQuery query, CancellationToken ct);

    /// <summary>The latest ACTIVE version of one id. Error.NotFound when the id is unknown or every
    /// version of it is deprecated.</summary>
    Task<Result<DefinitionRecord>> Latest(string id, CancellationToken ct);

    /// <summary>One exact version, readable even when deprecated — an entity pinned to a deprecated
    /// version must keep resolving for its whole life.</summary>
    Task<Result<DefinitionRecord>> Get(string id, int version, CancellationToken ct);

    /// <summary>Flips one version to Deprecated. Idempotent when already deprecated; Error.NotFound
    /// when the version does not exist.</summary>
    Task<Result<Unit>> Deprecate(string id, int version, CancellationToken ct);
}
