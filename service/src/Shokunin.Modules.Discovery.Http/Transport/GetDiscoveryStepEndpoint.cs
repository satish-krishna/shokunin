using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Discovery.Domain;
using Shokunin.Web;

namespace Shokunin.Modules.Discovery.Transport;

/// <summary>Full metadata, JSON schemas, capabilities, and branchable enum fields for one workflow step or built-in shape.</summary>
internal sealed class GetDiscoveryStepEndpoint(IStepDiscovery discovery)
    : ResultEndpoint<GetDiscoveryStepRequest, DiscoveryStepResponse>
{
    public override void Configure()
    {
        Get("/v1/discovery/steps/{logicalName}");
        Policies(Shokunin.SharedKernel.Scopes.DefinitionsRead);
    }

    public override async Task HandleAsync(GetDiscoveryStepRequest req, CancellationToken ct)
    {
        await SendResultAsync(discovery.GetStep(req.LogicalName), DiscoveryStepResponse.From, ct);
    }
}
