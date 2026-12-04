using System;
using System.Reflection;
using Shokunin.Workflows.Steps;

namespace Shokunin.Workflows.Metadata;

/// <summary>
/// Resolves <see cref="StepMetadata"/> from a concrete step <see cref="Type"/> implementing
/// <see cref="IStepMetadata"/> without instantiating the step body.
/// </summary>
public static class StepMetadataResolver
{
    private static readonly MethodInfo InterfaceGetter =
        typeof(IStepMetadata).GetProperty(nameof(IStepMetadata.Metadata))!.GetMethod!;

    public static bool TryResolve(Type stepType, out StepMetadata? metadata)
    {
        ArgumentNullException.ThrowIfNull(stepType);

        if (stepType.IsAbstract || stepType.IsInterface || !typeof(IStepMetadata).IsAssignableFrom(stepType))
        {
            metadata = null;
            return false;
        }

        // GetInterfaceMap handles both implicit and explicit static interface implementations
        // without constructing an instance of stepType.
        var map = stepType.GetInterfaceMap(typeof(IStepMetadata));
        for (var i = 0; i < map.InterfaceMethods.Length; i++)
        {
            if (map.InterfaceMethods[i] == InterfaceGetter)
            {
                var targetMethod = map.TargetMethods[i];
                metadata = (StepMetadata?)targetMethod.Invoke(null, null);
                return true;
            }
        }

        metadata = null;
        return false;
    }

    public static StepMetadata ResolveRequired(Type stepType, string? logicalName = null)
    {
        ArgumentNullException.ThrowIfNull(stepType);
        var contextName = logicalName ?? stepType.FullName ?? stepType.Name;

        if (!TryResolve(stepType, out var metadata))
        {
            throw new InvalidOperationException(
                $"Step type '{stepType.FullName}' (registered as '{contextName}') does not implement " +
                $"{nameof(IStepMetadata)}. Implement {nameof(IStepMetadata)} on the step type or supply explicit " +
                $"{nameof(StepMetadata)} at registration time.");
        }

        StepMetadataValidator.Validate(metadata!, contextName);
        return metadata!;
    }

    public static bool IsSchemaStepType(Type stepType)
    {
        ArgumentNullException.ThrowIfNull(stepType);
        for (var current = stepType; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(SchemaStep<,>))
            {
                return true;
            }
        }

        return false;
    }
}
