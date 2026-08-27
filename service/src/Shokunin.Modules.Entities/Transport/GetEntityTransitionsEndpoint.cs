using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

internal sealed class GetEntityTransitionsEndpoint(EntityReader reader)
    : ResultEndpoint<GetEntityRequest, IReadOnlyList<TransitionResponse>>
{
    public override void Configure()
    {
        Get("/v1/entities/{id}/transitions");
        Policies(Shokunin.SharedKernel.Scopes.EntitiesRead);
    }

    public override async Task HandleAsync(GetEntityRequest req, CancellationToken ct) =>
        await SendResultAsync(
            reader.Transitions(req.Id),
            records => records.Select(TransitionResponse.FromRecord).ToList(),
            ct);
}
