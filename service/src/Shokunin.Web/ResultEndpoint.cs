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

    /// <summary>The creating overload, defaulting to 201. See the four-argument overload for why the
    /// status is a parameter rather than a constant.</summary>
    protected Task SendResultAsync<T>(
        Result<T> result, Func<T, TResponse> map, Func<T, string?> createdLocation, CancellationToken ct) =>
        SendResultAsync(result, map, createdLocation, 201, ct);

    /// <summary>
    /// The creating overload with an explicit success status. 201 means "this resource now exists and
    /// is complete"; 202 means "this submission is recorded and its consequences are still unfolding",
    /// which is what command intake answers even when the transition itself already committed, because
    /// the activity it launched has not.
    /// </summary>
    /// <remarks>
    /// A parameter rather than a second endpoint base type, deliberately: SK0001 exists to keep every
    /// endpoint's status mapping in this one class, and a sibling AcceptedEndpoint would give that
    /// story two homes. <paramref name="createdLocation"/> returning null still sends 200 regardless of
    /// <paramref name="createdStatus"/> -- the status applies to a success that created something.
    /// </remarks>
    protected async Task SendResultAsync<T>(
        Result<T> result,
        Func<T, TResponse> map,
        Func<T, string?> createdLocation,
        int createdStatus,
        CancellationToken ct)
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
            await Send.ResponseAsync(map(result.Value!), createdStatus, ct);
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
