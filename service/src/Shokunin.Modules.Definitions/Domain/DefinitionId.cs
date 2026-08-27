using Shokunin.SharedKernel;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>
/// The catalog's client-supplied id, guarded by the shared ResourceId rule — the same one EntityId
/// and CommandId use, because a definition id carries the identical hazards and three copies of a
/// rule is three places for it to drift.
/// </summary>
public static class DefinitionId
{
    public const int MaxLength = ResourceId.MaxLength;

    public static Result<string> Validate(string? id) => ResourceId.Validate(id, "A definition id");
}
