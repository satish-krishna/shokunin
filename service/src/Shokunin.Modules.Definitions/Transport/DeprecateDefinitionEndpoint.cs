using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>Soft deprecation. A hard delete would strand every entity pinned to this version and fail
/// at dispatch time, far from the delete that caused it — so this hides the version from the default
/// listing and stops new entities pinning it, and never removes anything.</summary>
/// <remarks>200 with a body rather than 204: the response says which version is now deprecated, which
/// makes an idempotent repeat self-describing instead of silent.</remarks>
internal sealed class DeprecateDefinitionEndpoint(IDefinitionStore store)
    : ResultEndpoint<DeprecateDefinitionRequest, DeprecateDefinitionResponse>
{
    public override void Configure()
    {
        Delete("/v1/definitions/{id}/versions/{version}");
        Policies(Shokunin.SharedKernel.Scopes.DefinitionsPublish);
    }

    public override async Task HandleAsync(DeprecateDefinitionRequest req, CancellationToken ct)
    {
        var id = DefinitionId.Validate(req.Id);
        if (!id.IsSuccess)
        {
            await SendResultAsync<string>(id, _ => null!, ct);
            return;
        }

        var deprecated = await store.Deprecate(req.Id, req.Version, ct);

        Result<DeprecateDefinitionResponse> result = deprecated.IsSuccess
            ? new DeprecateDefinitionResponse
            {
                Id = req.Id,
                Version = req.Version,
                Status = DefinitionStatus.Deprecated.ToString(),
            }
            : deprecated.Error!;

        await SendResultAsync(result, r => r, ct);
    }
}
