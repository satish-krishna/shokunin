using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Shokunin.Web;

/// <summary>The terminal handler for anything that was not an expected failure. Expected failures
/// travel as Result/Error and are mapped by ResultEndpoint; reaching here means a genuine fault.
/// The caller gets a correlation id and nothing else -- no message, no stack frame, no inner
/// exception -- because to a caller you do not control those are a security finding rather than a
/// courtesy. The detail stays in the log, tied to the same id.</summary>
public sealed class FallbackExceptionHandler(ILogger<FallbackExceptionHandler> log) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext ctx, Exception ex, CancellationToken ct)
    {
        var correlationId = ctx.TraceIdentifier;
        log.LogError(ex, "Unhandled exception {CorrelationId}", correlationId);

        await Results.Problem(
            title: "An unexpected error occurred.",
            statusCode: StatusCodes.Status500InternalServerError,
            extensions: new Dictionary<string, object?> { ["correlationId"] = correlationId }
        ).ExecuteAsync(ctx);

        return true;
    }
}
