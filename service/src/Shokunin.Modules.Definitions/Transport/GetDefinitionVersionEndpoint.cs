using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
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
        AllowAnonymous();
    }

    public override async Task HandleAsync(GetDefinitionVersionRequest req, CancellationToken ct) =>
        await SendResultAsync(await store.Get(req.Id, req.Version, ct), DefinitionResponse.From, ct);
}
