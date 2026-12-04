using System.Reflection;

namespace Shokunin.Modules.Entities.Transport;

/// <summary>Explicit assembly anchor for the Entities module's HTTP endpoints.</summary>
public static class EntitiesHttpEndpoints
{
    public static Assembly Assembly => typeof(EntitiesHttpEndpoints).Assembly;
}
