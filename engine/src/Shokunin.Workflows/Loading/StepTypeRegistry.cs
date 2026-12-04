using System;
using System.Collections.Generic;
using System.Linq;
using Shokunin.Workflows.Metadata;
using WorkflowCore.Interface;

namespace Shokunin.Workflows.Loading;

/// <summary>
/// Default <see cref="IStepTypeRegistry"/> implementation: a name-keyed lookup table of concrete
/// step <see cref="Type"/>s and their mandatory <see cref="StepMetadata"/>, constructed with its full
/// map up front so it can be registered as a singleton in DI. Deliberately NOT a static default:
/// which step types are available is entirely app-defined, there is nothing to seed here.
/// </summary>
public class StepTypeRegistry : IStepTypeRegistry
{
    private readonly Dictionary<string, StepRegistration> _registrations;

    /// <summary>
    /// Constructs the registry from an app-supplied logical-name -&gt; concrete-Type map. Case
    /// insensitive, matching <c>Shokunin.Workflows.Binding.BinderRegistry</c>'s convention for
    /// language names. Every registered step type must implement <see cref="IStepMetadata"/> and
    /// pass <see cref="StepMetadataValidator"/>; reserved built-in shape keys are rejected.
    /// </summary>
    public StepTypeRegistry(IEnumerable<KeyValuePair<string, Type>> types)
    {
        ArgumentNullException.ThrowIfNull(types);

        _registrations = new Dictionary<string, StepRegistration>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, type) in types)
        {
            ValidateLogicalNameAndType(name, type);
            var metadata = StepMetadataResolver.ResolveRequired(type, name);
            _registrations[name] = new StepRegistration(
                name,
                type,
                metadata,
                StepMetadataResolver.IsSchemaStepType(type));
        }
    }

    /// <summary>
    /// Constructs the registry from explicit <see cref="StepRegistration"/> entries (supporting both
    /// <see cref="IStepMetadata"/> steps and raw third-party <see cref="IStepBody"/> adapters supplied
    /// with explicit <see cref="StepMetadata"/>). Validates every entry fail-fast.
    /// </summary>
    public StepTypeRegistry(IEnumerable<StepRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);

        _registrations = new Dictionary<string, StepRegistration>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in registrations)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ValidateLogicalNameAndType(entry.LogicalName, entry.StepType);
            StepMetadataValidator.Validate(entry.Metadata, entry.LogicalName);
            _registrations[entry.LogicalName] = entry with
            {
                IsSchemaStep = StepMetadataResolver.IsSchemaStepType(entry.StepType),
            };
        }
    }

    /// <inheritdoc />
    public Type Resolve(string logicalName)
    {
        if (_registrations.TryGetValue(logicalName, out var registration))
        {
            return registration.StepType;
        }

        var known = string.Join(", ", _registrations.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        throw new InvalidOperationException(
            $"Unknown stepType '{logicalName}'. No step type is registered for it. " +
            $"Registered step types: {(known.Length == 0 ? "(none)" : known)}.");
    }

    /// <inheritdoc />
    public bool TryGetRegistration(string logicalName, out StepRegistration? registration)
    {
        if (string.IsNullOrWhiteSpace(logicalName))
        {
            registration = null;
            return false;
        }

        return _registrations.TryGetValue(logicalName, out registration);
    }

    /// <inheritdoc />
    public IReadOnlyCollection<StepRegistration> GetAll() =>
        _registrations.Values
            .OrderBy(r => r.LogicalName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static void ValidateLogicalNameAndType(string logicalName, Type stepType)
    {
        if (string.IsNullOrWhiteSpace(logicalName))
        {
            throw new ArgumentException("Step logical name is required.", nameof(logicalName));
        }

        if (BuiltInStepShapeCatalog.Default.IsReservedShapeKey(logicalName))
        {
            throw new ArgumentException(
                $"Step logical name '{logicalName}' collides with a reserved built-in workflow step shape.",
                nameof(logicalName));
        }

        ArgumentNullException.ThrowIfNull(stepType);
        if (!typeof(IStepBody).IsAssignableFrom(stepType) || stepType.IsAbstract || stepType.IsInterface)
        {
            throw new ArgumentException(
                $"Step type '{stepType.FullName}' must be a concrete type implementing {nameof(IStepBody)}.",
                nameof(stepType));
        }
    }
}
