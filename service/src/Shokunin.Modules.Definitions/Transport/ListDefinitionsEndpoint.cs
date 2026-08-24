using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>The latest version of every definition, so a caller can discover what is deployable before
/// asking to run it. Deprecated versions are hidden unless asked for.</summary>
internal sealed class ListDefinitionsEndpoint(IDefinitionStore store)
    : ResultEndpoint<ListDefinitionsRequest, ListDefinitionsResponse>
{
    public override void Configure()
    {
        Get("/v1/definitions");
        AllowAnonymous();
    }

    public override async Task HandleAsync(ListDefinitionsRequest req, CancellationToken ct)
    {
        DefinitionKind? kind = null;
        if (!string.IsNullOrWhiteSpace(req.Kind))
        {
            if (!Enum.TryParse<DefinitionKind>(req.Kind, ignoreCase: true, out var parsed))
            {
                await SendResultAsync(
                    Result<ListDefinitionsResponse>.Failure(
                        Error.Validation($"unknown definition kind '{req.Kind}'; expected 'Workflow' or 'Statechart'")),
                    r => r,
                    ct);
                return;
            }

            kind = parsed;
        }

        var summaries = await store.List(new DefinitionQuery(kind, req.IncludeDeprecated ?? false), ct);

        Result<ListDefinitionsResponse> result = new ListDefinitionsResponse
        {
            Definitions = summaries.Select(DefinitionSummaryResponse.From).ToArray(),
        };

        await SendResultAsync(result, r => r, ct);
    }
}
