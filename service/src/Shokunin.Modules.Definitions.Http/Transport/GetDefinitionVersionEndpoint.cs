using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>One exact version, readable even when deprecated — an entity pinned to a deprecated
/// version must keep resolving for its whole life, which is the contract Slice 2 builds on.</summary>
internal sealed class GetDefinitionVersionEndpoint(IDefinitionStore store)
    : ResultEndpoint<GetDefinitionVersionRequest, DefinitionResponse>
{
    public override void Configure()
    {
        Get("/v1/definitions/{id}/versions/{version}");
        Policies(Shokunin.SharedKernel.Scopes.DefinitionsRead);
    }

    public override async Task HandleAsync(GetDefinitionVersionRequest req, CancellationToken ct)
    {
        var id = DefinitionId.Validate(req.Id);
        if (!id.IsSuccess)
        {
            await SendResultAsync<string>(id, _ => null!, ct);
            return;
        }

        await SendResultAsync(await store.Get(req.Id, req.Version, ct), DefinitionResponse.From, ct);
    }
}
