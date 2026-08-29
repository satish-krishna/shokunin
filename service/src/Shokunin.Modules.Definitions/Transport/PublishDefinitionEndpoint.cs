using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>Publishes a definition. 201 with a Location on a new version, 200 on a content-hash match
/// against the current latest, 400 carrying the loader's own message when it does not load.</summary>
/// <remarks>Created versus existing is not inferred here — PublishOutcome.Created carries it out of the
/// store, which is the only place that knows. Inferring it would mean an extra read on the publish path
/// to reconstruct a fact that was already established one call earlier, and a content-hash match
/// returns a perfectly ordinary record with nothing to distinguish it.</remarks>
internal sealed class PublishDefinitionEndpoint(DefinitionPublisher publisher, ICurrentUser currentUser)
    : ResultEndpoint<PublishDefinitionRequest, DefinitionResponse>
{
    public override void Configure()
    {
        Post("/v1/definitions");
        Policies(Shokunin.SharedKernel.Scopes.DefinitionsPublish);

        // The framework infers only the 200 from the endpoint's response type, so the primary success
        // path — 201 with a Location on a new version — was absent from the published document and from
        // every client generated off it. BOTH are declared here: declaring only the 201 does not ADD to
        // the inferred set, it REPLACES it, and the 200 a content-hash match returns would go missing
        // in the other direction. The Location header the 201 carries is still undeclared: neither
        // FastEndpoints 8.2.0 nor the RouteHandlerBuilder surface it routes through can attach a
        // response header to a declared status, and reaching it would take a custom NSwag operation
        // processor registered host-wide — a bigger change than the status this fix exists to correct.
        Description(x => x
            .Produces<DefinitionResponse>(200)
            .Produces<DefinitionResponse>(201));
    }

    public override async Task HandleAsync(PublishDefinitionRequest req, CancellationToken ct)
    {
        if (!Enum.TryParse<DefinitionKind>(req.Kind, ignoreCase: true, out var kind))
        {
            await SendResultAsync(
                Result<PublishOutcome>.Failure(
                    Error.Validation($"unknown definition kind '{req.Kind}'; expected 'Workflow' or 'Statechart'")),
                outcome => DefinitionResponse.From(outcome.Record),
                ct);
            return;
        }

        // CreatedBy comes from the ambient caller, never from the body: an unattributed publish is
        // better than one attributed to whatever the request claimed.
        var result = await publisher.Publish(
            new DefinitionDraft(req.Id, kind, req.Text, currentUser.Actor), ct);

        await SendResultAsync(
            result,
            outcome => DefinitionResponse.From(outcome.Record),
            outcome => outcome.Created
                ? $"/v1/definitions/{outcome.Record.Id}/versions/{outcome.Record.Version}"
                : null,
            ct);
    }
}
