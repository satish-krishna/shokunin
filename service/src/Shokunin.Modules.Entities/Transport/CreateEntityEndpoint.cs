using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json.Linq;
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

        // The framework infers only 200 from the endpoint's response type, and this endpoint never
        // sends 200 -- SendResultAsync's three-argument overload always supplies a Location, so every
        // success is 201. Declaring it here REPLACES the inferred set, matching
        // SubmitCommandEndpoint's and PublishDefinitionEndpoint's Configure. Left undeclared, the
        // published document and every generated client claimed 200 for an endpoint that never sends
        // it -- caught by OpenApiDeclaredStatusTests, which pins every creating endpoint's declared
        // success status against what it actually returns.
        Description(x => x.Produces<EntityResponse>(201));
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
