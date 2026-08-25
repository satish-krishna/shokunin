using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// The one guard on a caller-supplied entity id, placed where both providers pass through it.
/// </summary>
/// <remarks>
/// The two providers cap an entity id differently: Postgres at 200 characters through EntityRow's EF
/// mapping, Mongo by the index-key limit on the unique entityId index. Unguarded, a long id is a
/// Postgres 22001 string-data truncation surfacing as a 500, and a clean success on Mongo. A '/' is a
/// separate problem: it breaks the /v1/entities/{id} route.
///
/// The limit counts CHARACTERS, not bytes, deliberately. Both providers clear 200 characters even for
/// multi-byte UTF-8, and rewriting this as a byte count would silently change what passes.
/// </remarks>
public static class EntityId
{
    public const int MaxLength = 200;

    public static Result<string> Validate(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Error.Validation("An entity id is required.");

        if (id.Length > MaxLength)
            return Error.Validation($"An entity id may be at most {MaxLength} characters.");

        if (id.Contains('/'))
            return Error.Validation("An entity id may not contain '/'.");

        return id;
    }
}
