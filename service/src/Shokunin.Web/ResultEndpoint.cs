using FastEndpoints;
using Shokunin.SharedKernel;

namespace Shokunin.Web;

/// <summary>Base endpoint that turns a Result envelope into a transport response: success sends the
/// mapped body, failure maps the error kind to an HTTP status. One place, so no endpoint invents its
/// own status handling.</summary>
public abstract class ResultEndpoint<TRequest, TResponse> : Endpoint<TRequest, TResponse>
    where TRequest : notnull
{
    protected Task SendResultAsync<T>(Result<T> result, Func<T, TResponse> map, CancellationToken ct) =>
        SendResultAsync(result, map, _ => null, ct);

    /// <summary>The creating overload: <paramref name="createdLocation"/> returns the Location value
    /// for a success that created something, or null for one that did not. It is a function of the
    /// VALUE rather than a flag on the call, because the only endpoint that needs it — publish — is
    /// also content-hash idempotent, so whether a given success created anything is knowable only from
    /// what came back. Kept here rather than in that endpoint so status handling stays in one
    /// place.</summary>
    protected async Task SendResultAsync<T>(
        Result<T> result, Func<T, TResponse> map, Func<T, string?> createdLocation, CancellationToken ct)
    {
        if (result.IsSuccess)
        {
            var location = createdLocation(result.Value!);
            if (location is null)
            {
                await Send.OkAsync(map(result.Value!), ct);
                return;
            }

            HttpContext.Response.Headers.Location = location;
            await Send.ResponseAsync(map(result.Value!), 201, ct);
            return;
        }

        var status = result.Error!.Kind switch
        {
            ErrorKind.NotFound => 404,
            ErrorKind.Validation => 400,
            ErrorKind.Conflict => 409,
            _ => 500,
        };
        AddError(result.Error.Message);
        await Send.ErrorsAsync(status, ct);
    }
}
