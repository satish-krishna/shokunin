namespace Shokunin.SharedKernel;

public enum ErrorKind { Validation, NotFound, Conflict, Unexpected }

public sealed record Error(string Code, string Message, ErrorKind Kind)
{
    public static Error NotFound(string message) => new("not_found", message, ErrorKind.NotFound);
    public static Error Conflict(string message) => new("conflict", message, ErrorKind.Conflict);
    public static Error Validation(string message) => new("validation", message, ErrorKind.Validation);

    /// <summary>A failure that is genuinely unexplained rather than a modeled outcome. It still maps to
    /// a 500 (ResultEndpoint's default arm), so this is not a way to soften one -- it is the way to
    /// carry a message with it, instead of letting a null flow onward and surface as a bare
    /// NullReferenceException at transport.</summary>
    public static Error Unexpected(string code, string message) => new(code, message, ErrorKind.Unexpected);
}
