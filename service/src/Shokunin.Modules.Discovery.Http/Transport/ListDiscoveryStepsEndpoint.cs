using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Discovery.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Discovery.Transport;

/// <summary>
/// Unified palette of all workflow steps (host-registered steps plus all 9 built-in workflow shapes).
/// </summary>
internal sealed class ListDiscoveryStepsEndpoint(IStepDiscovery discovery)
    : ResultEndpoint<ListDiscoveryStepsRequest, ListDiscoveryStepsResponse>
{
    public override void Configure()
    {
        Get("/v1/discovery/steps");
        Policies(Shokunin.SharedKernel.Scopes.DefinitionsRead);
    }

    public override async Task HandleAsync(ListDiscoveryStepsRequest req, CancellationToken ct)
    {
        StepKind? kind = null;
        if (!string.IsNullOrWhiteSpace(req.Kind))
        {
            if (!Enum.TryParse<StepKind>(req.Kind, ignoreCase: true, out var parsed)
                || !Enum.IsDefined(parsed))
            {
                await SendResultAsync(
                    Result<ListDiscoveryStepsResponse>.Failure(
                        Error.Validation($"unknown step kind '{req.Kind}'; expected 'schemaStep', 'customStep', or 'builtIn'.")),
                    r => r,
                    ct);
                return;
            }

            kind = parsed;
        }

        var items = discovery.ListSteps(new StepDiscoveryQuery(
            Kind: kind,
            Category: req.Category,
            Tag: req.Tag,
            Search: req.Search,
            IncludeDeprecated: req.IncludeDeprecated ?? false,
            IncludeSchemas: req.IncludeSchemas ?? false));

        Result<ListDiscoveryStepsResponse> result = new ListDiscoveryStepsResponse
        {
            Items = items.Select(DiscoveryStepResponse.From).ToArray(),
        };

        await SendResultAsync(result, r => r, ct);
    }
}
