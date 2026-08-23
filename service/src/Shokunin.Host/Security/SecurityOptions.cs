namespace Shokunin.Host.Security;

/// <summary>Bound from the "Security" configuration section.</summary>
public sealed class SecurityOptions
{
    /// <summary>Development affordance ONLY. When true, the host trusts an X-Shokunin-Actor request
    /// header as the caller's identity, so a statechart's transition log is readable while the API
    /// is being driven by hand before authentication exists. Defaults to false, and must stay false
    /// in any deployed environment: a trusted identity header with no authentication in front of it
    /// lets any caller claim to be anyone. Delete this option, HeaderCurrentUser, and the
    /// appsettings.Development.json entry when the authentication slice lands (ADR-0027).</summary>
    public bool AllowActorHeader { get; set; }
}
