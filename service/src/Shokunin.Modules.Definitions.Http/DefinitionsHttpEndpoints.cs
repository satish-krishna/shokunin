using System.Reflection;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>Explicit assembly anchor for the Definitions module's HTTP endpoints.</summary>
public static class DefinitionsHttpEndpoints
{
    public static Assembly Assembly => typeof(DefinitionsHttpEndpoints).Assembly;
}
