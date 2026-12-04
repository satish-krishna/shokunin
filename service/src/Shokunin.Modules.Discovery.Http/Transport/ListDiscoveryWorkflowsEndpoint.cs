using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Discovery.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Discovery.Transport;

/// <summary>Lists discoverable workflows (catalog-persisted and code-registered, excluding internal engine workflows).</summary>
internal sealed class ListDiscoveryWorkflowsEndpoint(IWorkflowDiscovery discovery)
    : ResultEndpoint<ListDiscoveryWorkflowsRequest, ListDiscoveryWorkflowsResponse>
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public override void Configure()
    {
        Get("/v1/discovery/workflows");
        Policies(Shokunin.SharedKernel.Scopes.DefinitionsRead);
    }

    public override async Task HandleAsync(ListDiscoveryWorkflowsRequest req, CancellationToken ct)
    {
        WorkflowSource? source = null;
        if (!string.IsNullOrWhiteSpace(req.Source))
        {
            if (!Enum.TryParse<WorkflowSource>(req.Source, ignoreCase: true, out var parsed)
                || !Enum.IsDefined(parsed))
            {
                await SendResultAsync(
                    Result<ListDiscoveryWorkflowsResponse>.Failure(
                        Error.Validation($"unknown workflow source '{req.Source}'; expected 'catalog' or 'code'.")),
                    r => r,
                    ct);
                return;
            }

            source = parsed;
        }

        var limit = req.Limit ?? DefaultLimit;
        if (limit < 1 || limit > MaxLimit)
        {
            await SendResultAsync(
                Result<ListDiscoveryWorkflowsResponse>.Failure(
                    Error.Validation($"limit must be between 1 and {MaxLimit}.")),
                r => r,
                ct);
            return;
        }

        var fingerprint = Fingerprint(req);
        string? afterId = null;
        if (!string.IsNullOrWhiteSpace(req.Cursor))
        {
            var decoded = Cursor.Decode(req.Cursor, fingerprint);
            if (!decoded.IsSuccess)
            {
                await SendResultAsync(Result<ListDiscoveryWorkflowsResponse>.Failure(decoded.Error!), r => r, ct);
                return;
            }

            var parts = decoded.Value!;
            if (parts.Length != 1 || string.IsNullOrWhiteSpace(parts[0]))
            {
                await SendResultAsync(
                    Result<ListDiscoveryWorkflowsResponse>.Failure(Error.Validation("cursor is malformed.")),
                    r => r,
                    ct);
                return;
            }

            afterId = parts[0];
        }

        var page = await discovery.ListWorkflows(
            new WorkflowDiscoveryQuery(
                Search: req.Search,
                Category: req.Category,
                Tag: req.Tag,
                Source: source,
                IncludeDeprecated: req.IncludeDeprecated ?? false,
                AfterId: afterId,
                Limit: limit),
            ct);

        Result<ListDiscoveryWorkflowsResponse> result = new ListDiscoveryWorkflowsResponse
        {
            Items = page.Items.Select(DiscoveryWorkflowSummaryResponse.From).ToArray(),
            NextCursor = page.NextId is null ? null : Cursor.Encode(fingerprint, page.NextId),
        };

        await SendResultAsync(result, r => r, ct);
    }

    private static string Fingerprint(ListDiscoveryWorkflowsRequest r) => string.Join(
        '|', r.Search ?? "", r.Category ?? "", r.Tag ?? "", r.Source ?? "", r.IncludeDeprecated?.ToString() ?? "");
}
