using System.Collections.Generic;
using Shokunin.SharedKernel;

namespace Shokunin.Host.Security;

/// <summary>The default until authentication lands: nobody is authenticated and nothing is
/// attributed. Endpoints depend on ICurrentUser from day one, so the swap to a real implementation
/// is one registration in Program.cs and touches no endpoint.</summary>
internal sealed class AnonymousCurrentUser : ICurrentUser
{
    public bool IsAuthenticated => false;

    public string? Actor => null;

    public IReadOnlySet<string> Scopes { get; } = new HashSet<string>();
}
