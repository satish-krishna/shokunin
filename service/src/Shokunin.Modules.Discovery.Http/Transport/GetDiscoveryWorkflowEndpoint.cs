using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Discovery.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Discovery.Transport;

/// <summary>Full discovery metadata, emitted events, schemas, and step references for one workflow.</summary>
internal sealed class GetDiscoveryWorkflowEndpoint(IWorkflowDiscovery discovery)
    : ResultEndpoint<GetDiscoveryWorkflowRequest, DiscoveryWorkflowDetailResponse>
{
    public override void Configure()
    {
        Get("/v1/discovery/workflows/{id}");
        Policies(Shokunin.SharedKernel.Scopes.DefinitionsRead);
    }

    public override async Task HandleAsync(GetDiscoveryWorkflowRequest req, CancellationToken ct)
    {
        if (req.Version is <= 0)
        {
            await SendResultAsync(
                Result<DiscoveryWorkflowDetailResponse>.Failure(Error.Validation("version must be a positive integer.")),
                r => r,
                ct);
            return;
        }

        var result = await discovery.GetWorkflow(req.Id, req.Version, ct);
        await SendResultAsync(result, DiscoveryWorkflowDetailResponse.From, ct);
    }
}
