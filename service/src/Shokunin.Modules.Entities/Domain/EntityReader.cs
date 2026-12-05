using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>Point reads over the engine's entity store, with not-found modeled as an Error.</summary>
/// <remarks>Transitions exists as a method rather than the endpoint calling IEntityStore.Log directly
/// because Log returns an EMPTY LIST for an unknown entity on every provider. Answering 200 [] there
/// would quietly assert that the entity exists and has no history, so the existence check below is
/// load-bearing rather than defensive.</remarks>
public sealed class EntityReader(IEntityStore entities, IEntityQuery query)
{
    public Result<EntityInstance> Get(string id) =>
        entities.Load(id) is { } e ? e : Error.NotFound($"Entity '{id}' was not found.");

    public Result<IReadOnlyList<TransitionRecord>> Transitions(string id) =>
        entities.Load(id) is null
            ? Error.NotFound($"Entity '{id}' was not found.")
            : Result<IReadOnlyList<TransitionRecord>>.Success(entities.Log(id));

    public async Task<Result<ChildSummary>> ChildrenSummary(string id, CancellationToken ct) =>
        entities.Load(id) is null
            ? Error.NotFound($"Entity '{id}' was not found.")
            : Result<ChildSummary>.Success(await query.SummarizeChildren(id, ct));
}
