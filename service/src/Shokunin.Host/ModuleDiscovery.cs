using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.DependencyModel;
using Shokunin.Hosting.AspNetCore;
using Shokunin.SharedKernel;

namespace Shokunin.Host;

/// <summary>
/// Discovers any extra <c>Shokunin.Modules.*</c> assemblies present in the test process's
/// <see cref="DependencyContext"/> (specifically <c>Shokunin.Modules.TestSupport</c> during
/// <c>WebApplicationFactory&lt;Program&gt;</c> runs) that are not already part of Shokunin's
/// explicitly registered built-in modules.
/// </summary>
internal static class ModuleDiscovery
{
    private static readonly HashSet<string> BuiltInModuleAssemblies = new(StringComparer.Ordinal)
    {
        "Shokunin.Modules.Workflows",
        "Shokunin.Modules.Workflows.Http",
        "Shokunin.Modules.Definitions",
        "Shokunin.Modules.Definitions.Http",
        "Shokunin.Modules.Entities",
        "Shokunin.Modules.Entities.Http",
    };

    public static void RegisterExtraTestModules(IShokuninWebBuilder builder)
    {
        var deps = DependencyContext.Default;
        if (deps is null)
        {
            return;
        }

        var extraAssemblies = deps.RuntimeLibraries
            .Where(l => l.Name.StartsWith("Shokunin.Modules.", StringComparison.Ordinal)
                        && !l.Name.EndsWith(".Contracts", StringComparison.Ordinal)
                        && !l.Name.Contains(".Persistence.", StringComparison.Ordinal)
                        && !BuiltInModuleAssemblies.Contains(l.Name))
            .Select(l => Assembly.Load(new AssemblyName(l.Name)))
            .Distinct()
            .ToArray();

        foreach (var assembly in extraAssemblies)
        {
            foreach (var moduleType in assembly.GetTypes()
                         .Where(t => typeof(IModule).IsAssignableFrom(t)
                                     && t is { IsAbstract: false, IsInterface: false }))
            {
                builder.AddModule((IModule)Activator.CreateInstance(moduleType)!);
            }

            builder.AddEndpointAssembly(assembly);
        }
    }
}
