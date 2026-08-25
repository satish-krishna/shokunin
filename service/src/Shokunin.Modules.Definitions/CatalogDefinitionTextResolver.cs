using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Statecharts.Definition;

namespace Shokunin.Modules.Definitions;

/// <summary>
/// The engine's IDefinitionTextResolver, implemented over this module's own store. Internal on
/// purpose: it is not a cross-module surface, so it needs nothing in Contracts, and the engine never
/// learns that a catalog exists.
/// </summary>
internal sealed class CatalogDefinitionTextResolver(IDefinitionStore store) : IDefinitionTextResolver
{
    public async Task<string?> Resolve(string definitionId, int version, CancellationToken ct)
    {
        var result = await store.Get(definitionId, version, ct);
        return result.IsSuccess ? result.Value!.Text : null;
    }
}
