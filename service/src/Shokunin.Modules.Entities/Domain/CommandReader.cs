using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>The point read behind GET /v1/commands/{id}, with not-found modeled as an Error.</summary>
public sealed class CommandReader(ICommandStore commands)
{
    public async Task<Result<CommandRecord>> Get(string commandId, CancellationToken ct) =>
        await commands.Read(commandId, ct) is { } record
            ? record
            : Error.NotFound($"Command '{commandId}' was not found.");
}
