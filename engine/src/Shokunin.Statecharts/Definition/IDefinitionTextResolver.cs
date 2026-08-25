using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Definition;

/// <summary>
/// The engine's entire view of a definition store: one exact version's raw text, or null when that
/// version does not exist. Deliberately read-only and deliberately text -- publishing, listing,
/// deprecation, and version arbitration are a host concern (ADR-0001, ADR-0031), and the engine
/// stays unaware that a catalog exists at all.
/// </summary>
public interface IDefinitionTextResolver
{
    Task<string?> Resolve(string definitionId, int version, CancellationToken ct);
}
