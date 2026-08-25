using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// The guard on a client-supplied command id. A command id is globally scoped rather than scoped per
/// entity, because /v1/commands/{id} is a top-level route and must address exactly one thing.
/// </summary>
public static class CommandId
{
    public const int MaxLength = ResourceId.MaxLength;

    public static Result<string> Validate(string? id) => ResourceId.Validate(id, "A command id");
}
