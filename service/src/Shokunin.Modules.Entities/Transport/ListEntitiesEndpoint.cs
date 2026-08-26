using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

internal sealed class ListEntitiesEndpoint(EntityLister lister)
    : ResultEndpoint<ListEntitiesRequest, ListEntitiesResponse>
{
    public override void Configure()
    {
        Get("/v1/entities");
        AllowAnonymous();
        // Declared explicitly rather than inferred: FastEndpoints infers a status from the response
        // type, which is how CreateEntityEndpoint shipped documented as 200 while returning 201.
        Description(b => b.Produces<ListEntitiesResponse>(200));
    }

    public override async Task HandleAsync(ListEntitiesRequest req, CancellationToken ct)
    {
        var fingerprint = Fingerprint(req);

        EntityKey? after = null;
        if (!string.IsNullOrWhiteSpace(req.Cursor))
        {
            var decoded = Cursor.Decode(req.Cursor, fingerprint);
            if (!decoded.IsSuccess)
            {
                await SendResultAsync(Result<ListEntitiesResponse>.Failure(decoded.Error!), r => r, ct);
                return;
            }

            var parts = decoded.Value!;
            if (parts.Length != 2
                || !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture,
                       DateTimeStyles.RoundtripKind, out var createdUtc))
            {
                await SendResultAsync(
                    Result<ListEntitiesResponse>.Failure(Error.Validation("cursor is malformed.")), r => r, ct);
                return;
            }

            after = new EntityKey(createdUtc, parts[1]);
        }

        var query = lister.BuildQuery(req.Type, req.State, req.Status, req.Sort, req.Order, after, req.Limit);
        if (!query.IsSuccess)
        {
            await SendResultAsync(Result<ListEntitiesResponse>.Failure(query.Error!), r => r, ct);
            return;
        }

        var page = await lister.List(query.Value!, ct);

        Result<ListEntitiesResponse> result = new ListEntitiesResponse
        {
            Items = page.Items.Select(EntitySummaryResponse.From).ToArray(),
            NextCursor = page.Next is null
                ? null
                : Cursor.Encode(
                    fingerprint,
                    page.Next.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
                    page.Next.Id),
        };

        await SendResultAsync(result, r => r, ct);
    }

    /// <summary>
    /// Identifies the filter set, sort field and direction a cursor was minted under. The LIMIT is
    /// deliberately excluded: changing page size mid-walk is legitimate and does not move the cursor's
    /// position in the order, where changing a filter or the sort does.
    /// </summary>
    private static string Fingerprint(ListEntitiesRequest r) =>
        string.Join('|', r.Type ?? "", r.State ?? "", r.Status ?? "", r.Sort ?? "", r.Order ?? "");
}
