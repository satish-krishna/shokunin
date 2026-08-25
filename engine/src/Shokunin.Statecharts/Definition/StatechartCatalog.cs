using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;

namespace Shokunin.Statecharts.Definition;

/// <summary>
/// Resolves a pinned definition version to a compiled, reusable <see cref="CompiledStatechart"/>.
/// </summary>
/// <remarks>
/// <para>
/// The cache is unbounded and never invalidated. That is sound for exactly one reason: ADR-0031 made
/// stored definition versions immutable, so a given (id, version) can never denote different text
/// than it did on first resolution. If that invariant is ever relaxed, this cache becomes a
/// correctness bug rather than an optimization -- the entry point to fix is here, not at the callers.
/// </para>
/// <para>
/// The initial-activity rejection below moved here from StatechartDispatcher's constructor. The
/// durable Create path writes the entity and returns WITHOUT launching an initial state's activity,
/// so such an entity would sit InProgress forever with no running work. Checking at compile time
/// rather than at host boot means one bad definition fails only the entities that use it. It stays
/// out of StatechartLoader on purpose: the in-memory StatechartRuntime.Create DOES launch an initial
/// activity, so the shape is legitimate there and rejecting it at load would remove a real capability.
/// </para>
/// </remarks>
public sealed class StatechartCatalog(
    IDefinitionTextResolver resolver, StatechartLoader loader, IPathBinder binder)
{
    private readonly ConcurrentDictionary<(string Id, int Version), CompiledStatechart> _cache = new();

    public Task<CompiledStatechart> Get(EntityInstance entity, CancellationToken ct) =>
        Get(entity.DefinitionId, entity.DefinitionVersion, ct);

    public async Task<CompiledStatechart> Get(string definitionId, int version, CancellationToken ct)
    {
        if (_cache.TryGetValue((definitionId, version), out var cached)) return cached;

        var text = await resolver.Resolve(definitionId, version, ct).ConfigureAwait(false);
        if (text is null)
        {
            throw new StatechartLoadException(
                $"Definition '{definitionId}' version {version} could not be resolved.");
        }

        var compiled = Compile(definitionId, version, text);

        // GetOrAdd rather than an assignment: two callers racing the same cold key both compile, and
        // the loser's instance is discarded. Compilation is pure, so a discarded duplicate is waste,
        // never a correctness problem -- and holding a lock across the resolver's I/O would be worse.
        return _cache.GetOrAdd((definitionId, version), compiled);
    }

    private CompiledStatechart Compile(string definitionId, int version, string text)
    {
        // No entityType guard here: StatechartLoader.Load already throws
        // StatechartLoadException("Definition 'entityType' must be a non-empty string.") for a blank
        // one, so a second check on this side of that call is unreachable by construction.
        var definition = loader.Load(text);

        var initial = definition.States[definition.Initial];
        if (!initial.Terminal && initial.Activity is not null)
        {
            throw new StatechartLoadException(
                $"Definition '{definitionId}' version {version} cannot be hosted durably: initial " +
                $"state '{definition.Initial}' declares activity '{initial.Activity}'. The durable " +
                "Create path does not launch an initial state's activity, so such an entity would sit " +
                "InProgress with no running work. Model the kickoff as a transition out of an " +
                "activity-less initial state.");
        }

        return new CompiledStatechart(
            definition, new TransitionResolver(binder), new DataSchemaValidator(definition.DataSchema));
    }
}
