using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>The latest ACTIVE version of one definition, full text included.</summary>
internal sealed class GetLatestDefinitionEndpoint(IDefinitionStore store)
    : ResultEndpoint<GetDefinitionRequest, DefinitionResponse>
{
    public override void Configure()
    {
        Get("/v1/definitions/{id}");
        Policies(Shokunin.SharedKernel.Scopes.DefinitionsRead);
    }

    public override async Task HandleAsync(GetDefinitionRequest req, CancellationToken ct)
    {
        var id = DefinitionId.Validate(req.Id);
        if (!id.IsSuccess)
        {
            await SendResultAsync<string>(id, _ => null!, ct);
            return;
        }

        await SendResultAsync(await store.Latest(req.Id, ct), DefinitionResponse.From, ct);
    }
}
