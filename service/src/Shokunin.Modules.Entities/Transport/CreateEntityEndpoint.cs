using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

internal sealed class CreateEntityEndpoint(EntityCreator creator)
    : ResultEndpoint<CreateEntityRequest, EntityResponse>
{
    public override void Configure()
    {
        Post("/v1/entities");
        AllowAnonymous();
    }

    public override async Task HandleAsync(CreateEntityRequest req, CancellationToken ct)
    {
        var command = new CreateEntityCommand(
            req.Id, req.DefinitionId, req.Version, JObject.Parse(req.Data.GetRawText()));

        await SendResultAsync(
            await creator.Create(command, ct),
            EntityResponse.From,
            e => $"/v1/entities/{e.Id}",
            ct);
    }
}
