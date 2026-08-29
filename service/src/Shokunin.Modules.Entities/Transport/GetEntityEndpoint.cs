using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

internal sealed class GetEntityEndpoint(EntityReader reader)
    : ResultEndpoint<GetEntityRequest, EntityResponse>
{
    public override void Configure()
    {
        Get("/v1/entities/{id}");
        Policies(Shokunin.SharedKernel.Scopes.EntitiesRead);
    }

    public override async Task HandleAsync(GetEntityRequest req, CancellationToken ct) =>
        await SendResultAsync(reader.Get(req.Id), EntityResponse.From, ct);
}
