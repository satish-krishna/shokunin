using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

internal sealed class CreateEntityEndpoint(EntityCreator creator)
    : ResultEndpoint<CreateEntityRequest, EntityResponse>
{
    public override void Configure()
    {
        Post("/v1/entities");
        Policies(Shokunin.SharedKernel.Scopes.EntitiesWrite);

        Description(x => x.Produces<EntityResponse>(201));
    }

    public override async Task HandleAsync(CreateEntityRequest req, CancellationToken ct)
    {
        var command = new CreateEntityCommand(
            req.Id, req.DefinitionId, req.Version, JsonObject.Create(req.Data)!, req.ParentId);

        await SendResultAsync(
            await creator.Create(command, ct),
            EntityResponse.From,
            e => $"/v1/entities/{e.Id}",
            ct);
    }
}
