using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Modules.Definitions.Contracts;

/// <summary>One version of one definition, as another module sees it. Deliberately narrower than
/// DefinitionRecord: deprecation status, content hash, publishing actor, and created timestamp are
/// catalog concerns and do not leak across the module boundary.</summary>
public sealed record CatalogEntry(string Id, int Version, string Kind, string Text);

/// <summary>
/// The catalog's entire cross-module surface: publish, and read back one pinned version. Listing,
/// deprecation, and actors are not here, because no other module has any business doing them.
/// </summary>
/// <remarks>
/// Kind travels as a string rather than as DefinitionKind, so the enum stays an internal detail of the
/// Definitions module and a caller does not take a type dependency on it to make one call. An unknown
/// kind fails the publish the same way an unknown kind on the HTTP surface does.
/// </remarks>
public interface IDefinitionCatalog
{
    /// <summary>Publishes the text and returns the version now current for that id — a new one if the
    /// content changed, the existing one if it did not. Throws when the definition does not load or the
    /// publish conflicts, because a module seeding at startup has no Result envelope to inspect and a
    /// silent failure here would leave the host running with no registered definition.</summary>
    Task<CatalogEntry> PublishAndRead(string id, string kind, string text, CancellationToken ct);

    /// <summary>Reads one exact version, deprecated or not. Null when it does not exist.</summary>
    Task<CatalogEntry?> Read(string id, int version, CancellationToken ct);
}
