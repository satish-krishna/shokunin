using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>The latest version of every definition, so a caller can discover what is deployable before
/// asking to run it. Deprecated versions are hidden unless asked for. Paged, sorted, and filtered on
/// the same keyset idiom GET /v1/entities uses (Cursor, Sort, Order, Limit) rather than a second one
/// invented for this catalog.</summary>
internal sealed class ListDefinitionsEndpoint(IDefinitionStore store)
    : ResultEndpoint<ListDefinitionsRequest, ListDefinitionsResponse>
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public override void Configure()
    {
        Get("/v1/definitions");
        Policies(Shokunin.SharedKernel.Scopes.DefinitionsRead);
    }

    public override async Task HandleAsync(ListDefinitionsRequest req, CancellationToken ct)
    {
        DefinitionKind? kind = null;
        if (!string.IsNullOrWhiteSpace(req.Kind))
        {
            // Enum.TryParse accepts numeric strings, so "99" parses to an undefined DefinitionKind
            // that then silently drops or mis-applies the filter and returns a wrong answer as a 200.
            // IsDefined is what rejects it.
            if (!Enum.TryParse<DefinitionKind>(req.Kind, ignoreCase: true, out var parsedKind)
                || !Enum.IsDefined(parsedKind))
            {
                await SendResultAsync(
                    Result<ListDefinitionsResponse>.Failure(
                        Error.Validation($"unknown definition kind '{req.Kind}'; expected 'Workflow' or 'Statechart'.")),
                    r => r,
                    ct);
                return;
            }

            kind = parsedKind;
        }

        var sort = DefinitionSort.CreatedUtc;
        if (!string.IsNullOrWhiteSpace(req.Sort))
        {
            // Same Enum.TryParse/IsDefined pairing as Kind above -- a bare TryParse would accept "99"
            // here too.
            if (!Enum.TryParse(req.Sort, ignoreCase: true, out sort) || !Enum.IsDefined(sort))
            {
                await SendResultAsync(
                    Result<ListDefinitionsResponse>.Failure(
                        Error.Validation($"unknown sort '{req.Sort}'; expected 'createdUtc' or 'id'.")),
                    r => r,
                    ct);
                return;
            }
        }

        // The default direction depends on the field: newest-first is what a caller means by
        // "createdUtc", and a-to-z is what they mean by "id".
        var order = sort == DefinitionSort.CreatedUtc ? SortOrder.Desc : SortOrder.Asc;
        if (!string.IsNullOrWhiteSpace(req.Order))
        {
            if (!Enum.TryParse(req.Order, ignoreCase: true, out order) || !Enum.IsDefined(order))
            {
                await SendResultAsync(
                    Result<ListDefinitionsResponse>.Failure(
                        Error.Validation($"unknown order '{req.Order}'; expected 'asc' or 'desc'.")),
                    r => r,
                    ct);
                return;
            }
        }

        var limit = req.Limit ?? DefaultLimit;
        if (limit < 1 || limit > MaxLimit)
        {
            await SendResultAsync(
                Result<ListDefinitionsResponse>.Failure(
                    Error.Validation($"limit must be between 1 and {MaxLimit}.")),
                r => r,
                ct);
            return;
        }

        var fingerprint = Fingerprint(req);

        DefinitionKey? after = null;
        if (!string.IsNullOrWhiteSpace(req.Cursor))
        {
            var decoded = Cursor.Decode(req.Cursor, fingerprint);
            if (!decoded.IsSuccess)
            {
                await SendResultAsync(Result<ListDefinitionsResponse>.Failure(decoded.Error!), r => r, ct);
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
                    Result<ListDefinitionsResponse>.Failure(Error.Validation("cursor is malformed.")), r => r, ct);
                return;
            }

            after = new DefinitionKey(createdUtc, parts[1]);
        }

        var query = new DefinitionQuery(
            kind,
            req.IncludeDeprecated ?? false,
            string.IsNullOrWhiteSpace(req.Name) ? null : req.Name,
            sort,
            order,
            after,
            limit);

        var page = await store.List(query, ct);

        Result<ListDefinitionsResponse> result = new ListDefinitionsResponse
        {
            Items = page.Items.Select(DefinitionSummaryResponse.From).ToArray(),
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
    private static string Fingerprint(ListDefinitionsRequest r) => string.Join(
        '|', r.Kind ?? "", r.IncludeDeprecated?.ToString() ?? "", r.Name ?? "", r.Sort ?? "", r.Order ?? "");
}
