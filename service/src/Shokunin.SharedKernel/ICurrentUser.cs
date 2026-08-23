using System.Collections.Generic;

namespace Shokunin.SharedKernel;

/// <summary>The caller, as a module sees it: a small shape, deliberately not a ClaimsPrincipal, so
/// HTTP and claims never leak into a module. The host owns the single implementation that knows
/// where identity came from.</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }

    /// <summary>The value written to a statechart TransitionRecord's By field, for example
    /// "user:pm" or "svc:kata-runner". Null when the caller is unauthenticated, which is honest:
    /// an unattributed transition is better than one attributed to whatever the body claimed.</summary>
    string? Actor { get; }

    IReadOnlySet<string> Scopes { get; }
}
