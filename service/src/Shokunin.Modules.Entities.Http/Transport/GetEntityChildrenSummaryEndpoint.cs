using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

internal sealed class GetEntityChildrenSummaryEndpoint(EntityReader reader)
    : ResultEndpoint<GetEntityRequest, ChildSummaryResponse>
{
    public override void Configure()
    {
        Get("/v1/entities/{id}/children/summary");
        Policies(Shokunin.SharedKernel.Scopes.EntitiesRead);
        Description(b => b.Produces<ChildSummaryResponse>(200));
    }

    public override async Task HandleAsync(GetEntityRequest req, CancellationToken ct) =>
        await SendResultAsync(
            await reader.ChildrenSummary(req.Id, ct),
            ChildSummaryResponse.From,
            ct);
}
