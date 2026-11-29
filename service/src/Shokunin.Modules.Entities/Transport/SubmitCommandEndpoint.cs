using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

/// <summary>
/// HTTP command intake. Answers 202 rather than 201 because the submission is recorded and its
/// consequences are still unfolding: a committed transition may have launched an activity or armed a
/// deadline that are both still in flight when this returns.
/// </summary>
internal sealed class SubmitCommandEndpoint(CommandSubmitter submitter)
    : ResultEndpoint<SubmitCommandRequest, CommandResponse>
{
    public override void Configure()
    {
        Post("/v1/entities/{id}/commands");
        Policies(Shokunin.SharedKernel.Scopes.CommandsSubmit);

        Description(x => x.Produces<CommandResponse>(202));
    }

    public override async Task HandleAsync(SubmitCommandRequest req, CancellationToken ct)
    {
        if (req.Payload is { ValueKind: not JsonValueKind.Object and not JsonValueKind.Null and not JsonValueKind.Undefined })
        {
            Result<CommandRecord> invalid = Error.Validation("The payload, when present, must be a JSON object.");
            await SendResultAsync(invalid, CommandResponse.From, ct);
            return;
        }

        var payload = req.Payload is { ValueKind: JsonValueKind.Object } obj ? JsonObject.Create(obj) : null;
        var command = new SubmitCommandCommand(req.CommandId, req.Id, req.Event, payload);

        await SendResultAsync(
            await submitter.Submit(command, ct),
            CommandResponse.From,
            c => $"/v1/commands/{c.CommandId}",
            202,
            ct);
    }
}
