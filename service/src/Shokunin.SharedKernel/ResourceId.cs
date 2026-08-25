namespace Shokunin.SharedKernel;

/// <summary>
/// The guard every client-supplied id in this service passes through. One implementation, because the
/// hazards are identical wherever such an id appears: Postgres caps these columns at 200 characters
/// while Mongo caps them by index-key length, so an unguarded long id is a 22001 string-data
/// truncation surfacing as a 500 on one provider and a clean success on the other; and a '/' breaks
/// any route that carries the id as a segment.
/// </summary>
/// <remarks>
/// The limit counts CHARACTERS, not bytes, deliberately. Both providers clear 200 characters even for
/// multi-byte UTF-8, and rewriting this as a byte count would silently change what passes.
/// The <c>label</c> is a capitalized, article-carrying noun phrase (e.g. "An entity id", "A command id")
/// used to open the error message. It affects only the message text; it can never change what is legal.
/// </remarks>
public static class ResourceId
{
    public const int MaxLength = 200;

    public static Result<string> Validate(string? id, string label)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Error.Validation($"{label} is required.");

        if (id.Length > MaxLength)
            return Error.Validation($"{label} may be at most {MaxLength} characters.");

        if (id.Contains('/'))
            return Error.Validation($"{label} may not contain '/'.");

        return id;
    }
}
