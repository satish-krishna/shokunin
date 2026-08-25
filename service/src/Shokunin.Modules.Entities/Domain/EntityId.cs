using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// The one guard on a caller-supplied entity id. The rules themselves live in
/// <see cref="ResourceId"/>, because a command id carries the identical hazards and two copies of a
/// guard drift apart exactly when it matters.
/// </summary>
public static class EntityId
{
    public const int MaxLength = ResourceId.MaxLength;

    public static Result<string> Validate(string? id) => ResourceId.Validate(id, "An entity id");
}
