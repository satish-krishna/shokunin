using System;

namespace Shokunin.Analyzers;

/// <summary>
/// SK0008's notion of "which module does this assembly belong to", and the reach decision built on it.
/// </summary>
/// <remarks>
/// A module's identity is the FIRST segment after "Shokunin.Modules.", and every assembly beneath that
/// segment is internal to the same module: Shokunin.Modules.Definitions.Persistence.Postgres belongs to
/// Definitions, not to some module called "Definitions.Persistence". Without that, the naive rule
/// red-lights four legitimate provider adapters the moment it is switched on, and the natural response
/// to a rule that cries wolf on its first build is to switch it off.
///
/// The .Contracts suffix is the one crossing that is allowed, which is why ModuleDiscovery already
/// excludes "*.Contracts" by name: a Contracts assembly is a public surface, not an internal.
/// </remarks>
internal static class ModuleIdentity
{
    private const string ModulePrefix = "Shokunin.Modules.";
    private const string ContractsSuffix = ".Contracts";

    /// <summary>The module an assembly belongs to, or null when the assembly is not part of any module
    /// (the host, the shared kernel, the web layer, an engine library, a NuGet package).</summary>
    public static string? ModuleOf(string? assemblyName)
    {
        if (assemblyName is null || !assemblyName.StartsWith(ModulePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var rest = assemblyName.Substring(ModulePrefix.Length);
        if (rest.Length == 0)
        {
            return null;
        }

        var dot = rest.IndexOf('.');
        return dot < 0 ? rest : rest.Substring(0, dot);
    }

    /// <summary>True when fromAssembly reaches a DIFFERENT module through anything other than that
    /// module's Contracts assembly.</summary>
    public static bool IsIllegalReach(string fromAssembly, string toAssembly)
    {
        var from = ModuleOf(fromAssembly);
        var to = ModuleOf(toAssembly);

        if (from is null || to is null || string.Equals(from, to, StringComparison.Ordinal))
        {
            return false;
        }

        return !string.Equals(toAssembly, ContractsAssemblyFor(to), StringComparison.Ordinal);
    }

    public static string ContractsAssemblyFor(string module) => ModulePrefix + module + ContractsSuffix;
}
