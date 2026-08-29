using System.Collections.Generic;
using Shokunin.SharedKernel;

namespace Shokunin.Host.Security;

/// <summary>The default until authentication lands: nobody is authenticated and nothing is
/// attributed. Endpoints depend on ICurrentUser from day one, so the swap to a real implementation
/// is one registration in Program.cs and touches no endpoint.
///
/// Nothing registers this type today -- HostComposition.ConfigureServices always wires
/// JwtCurrentUser now that authentication is real. It stays deliberately: it is what a genuinely
/// anonymous endpoint (one that opts out via AllowAnonymous, e.g. health) should see if it ever
/// resolves ICurrentUser, and it documents the pre-authentication default this replaced.</summary>
internal sealed class AnonymousCurrentUser : ICurrentUser
{
    public bool IsAuthenticated => false;

    public string? Actor => null;

    public IReadOnlySet<string> Scopes { get; } = new HashSet<string>();
}
