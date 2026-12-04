using System.Reflection;

namespace Shokunin.Modules.Discovery.Transport;

/// <summary>Explicit assembly anchor for the Discovery module's HTTP endpoints.</summary>
public static class DiscoveryHttpEndpoints
{
    public static Assembly Assembly => typeof(DiscoveryHttpEndpoints).Assembly;
}
