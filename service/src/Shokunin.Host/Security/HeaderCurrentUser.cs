using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Shokunin.SharedKernel;

namespace Shokunin.Host.Security;

/// <summary>Reads the caller's identity from a request header. Registered only when
/// SecurityOptions.AllowActorHeader is true, which is a development-only setting: when it is
/// false this type is not in the container at all, so the header cannot be read even by accident.
/// Still reports IsAuthenticated false: a header is an attribution, not an authentication, and
/// saying otherwise would be the lie the whole seam exists to avoid.</summary>
internal sealed class HeaderCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    public const string HeaderName = "X-Shokunin-Actor";

    public bool IsAuthenticated => false;

    public string? Actor =>
        accessor.HttpContext?.Request.Headers.TryGetValue(HeaderName, out var values) == true
        && values.Count > 0
        && !string.IsNullOrWhiteSpace(values[0])
            ? values[0]
            : null;

    public IReadOnlySet<string> Scopes { get; } = new HashSet<string>();
}
