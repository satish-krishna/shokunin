using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

internal sealed class GetCommandEndpoint(CommandReader reader)
    : ResultEndpoint<GetCommandRequest, CommandResponse>
{
    public override void Configure()
    {
        Get("/v1/commands/{id}");
        Policies(Shokunin.SharedKernel.Scopes.CommandsRead);
    }

    public override async Task HandleAsync(GetCommandRequest req, CancellationToken ct) =>
        await SendResultAsync(await reader.Get(req.Id, ct), CommandResponse.From, ct);
}
