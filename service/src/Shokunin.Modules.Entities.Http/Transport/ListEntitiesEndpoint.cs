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
        Policies(Shokunin.SharedKernel.Scopes.EntitiesRead);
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
                       DateTimeStyles.RoundtripKind, out var createdUtc)
                // Kind must be UTC, not merely parseable. RoundtripKind yields Unspecified for a
                // timestamp carrying no 'Z' and no offset, and Local for one carrying an offset --
                // neither of which a server-minted cursor produces, but both of which a forged one can.
                // Npgsql refuses to write a non-UTC DateTime to a timestamp-with-time-zone column (a 500),
                // while the Mongo driver silently coerces it through ToUniversalTime (a wrong page as a
                // 200). Rejecting here keeps both providers on the same 400.
                || createdUtc.Kind != DateTimeKind.Utc)
            {
                await SendResultAsync(
                    Result<ListEntitiesResponse>.Failure(Error.Validation("cursor is malformed.")), r => r, ct);
                return;
            }

            after = new EntityKey(createdUtc, parts[1]);
        }

        var query = lister.BuildQuery(
            req.Type, req.State, req.Status, req.Sort, req.Order, after, req.Limit, req.ParentId, req.RootOnly);
        if (!query.IsSuccess)
        {
            await SendResultAsync(Result<ListEntitiesResponse>.Failure(query.Error!), r => r, ct);
            return;
        }

        var filter = lister.ParseFilter(req.Filter);
        if (!filter.IsSuccess)
        {
            await SendResultAsync(Result<ListEntitiesResponse>.Failure(filter.Error!), r => r, ct);
            return;
        }

        var fields = lister.ParseFields(req.Fields);
        if (!fields.IsSuccess)
        {
            await SendResultAsync(Result<ListEntitiesResponse>.Failure(fields.Error!), r => r, ct);
            return;
        }

        var page = await lister.List(query.Value!, filter.Value, ct);

        Result<ListEntitiesResponse> result = new ListEntitiesResponse
        {
            Items = page.Items.Select(e => EntitySummaryResponse.From(e, fields.Value)).ToArray(),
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
    /// Identifies the filter set, sort field and direction a cursor was minted under. LIMIT and
    /// FIELDS are deliberately excluded: changing page size or projection mid-walk does not move
    /// the cursor's position in the order, whereas changing any filter (including JMESPath
    /// <c>filter</c>, <c>parentId</c>, or <c>rootOnly</c>) or sort does. When optional filters are
    /// absent the fingerprint format matches the pre-existing five-segment shape so existing cursors
    /// remain valid.
    /// </summary>
    private static string Fingerprint(ListEntitiesRequest r)
    {
        var fp = string.Join('|', r.Type ?? "", r.State ?? "", r.Status ?? "", r.Sort ?? "", r.Order ?? "");
        if (!string.IsNullOrWhiteSpace(r.Filter))
        {
            fp = $"{fp}|{r.Filter.Trim()}";
        }

        if (!string.IsNullOrWhiteSpace(r.ParentId))
        {
            fp = $"{fp}|p:{r.ParentId}";
        }

        if (r.RootOnly == true)
        {
            fp = $"{fp}|root:1";
        }

        return fp;
    }
}
