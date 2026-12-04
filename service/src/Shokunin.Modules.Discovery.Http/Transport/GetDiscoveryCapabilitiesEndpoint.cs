using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Discovery.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Discovery.Transport;

/// <summary>Bootstrap metadata for workflow and statechart builders: registered expression languages and statechart conventions.</summary>
internal sealed class GetDiscoveryCapabilitiesEndpoint(ICapabilitiesDiscovery discovery)
    : ResultEndpoint<GetDiscoveryCapabilitiesRequest, DiscoveryCapabilitiesResponse>
{
    public override void Configure()
    {
        Get("/v1/discovery/capabilities");
        Policies(Shokunin.SharedKernel.Scopes.DefinitionsRead);
    }

    public override async Task HandleAsync(GetDiscoveryCapabilitiesRequest req, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(req.Section)
            && !string.Equals(req.Section, "expressionLanguages", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(req.Section, "statechart", StringComparison.OrdinalIgnoreCase))
        {
            await SendResultAsync(
                Result<DiscoveryCapabilitiesResponse>.Failure(
                    Error.Validation($"unknown capabilities section '{req.Section}'; expected 'expressionLanguages' or 'statechart'.")),
                r => r,
                ct);
            return;
        }

        Result<DiscoveryCapabilitiesResponse> result = DiscoveryCapabilitiesResponse.From(
            discovery.GetCapabilities(),
            req.Section);

        await SendResultAsync(result, r => r, ct);
    }
}
