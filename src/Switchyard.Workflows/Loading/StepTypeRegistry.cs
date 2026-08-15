using System;
using System.Collections.Generic;
using System.Linq;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// Default <see cref="IStepTypeRegistry"/> implementation: a name-keyed lookup table of concrete
/// step <see cref="Type"/>s, constructed with its full map up front so it can be registered as a
/// singleton in DI (e.g. <c>services.AddSingleton&lt;IStepTypeRegistry&gt;(new StepTypeRegistry(map))</c>)
/// -- same shape as <c>Switchyard.Workflows.Binding.BinderRegistry</c>. Deliberately NOT a static
/// default: which step types are available is entirely app-defined, there is nothing to seed here.
/// </summary>
public class StepTypeRegistry : IStepTypeRegistry
{
    private readonly Dictionary<string, Type> _types;

    /// <summary>
    /// Constructs the registry from an app-supplied logical-name -&gt; concrete-Type map. Case
    /// insensitive, matching <c>Switchyard.Workflows.Binding.BinderRegistry</c>'s convention for
    /// language names.
    /// </summary>
    public StepTypeRegistry(IEnumerable<KeyValuePair<string, Type>> types)
    {
        ArgumentNullException.ThrowIfNull(types);

        _types = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, type) in types)
        {
            _types[name] = type;
        }
    }

    /// <inheritdoc />
    public Type Resolve(string logicalName)
    {
        if (_types.TryGetValue(logicalName, out var type))
        {
            return type;
        }

        var known = string.Join(", ", _types.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        throw new InvalidOperationException(
            $"Unknown stepType '{logicalName}'. No step type is registered for it. " +
            $"Registered step types: {(known.Length == 0 ? "(none)" : known)}.");
    }
}
