using System;
using System.Collections.Generic;
using Shokunin.Workflows.Metadata;

namespace Shokunin.Workflows.Loading;

/// <summary>
/// One registered workflow step entry combining its logical name, concrete CLR <see cref="Type"/>,
/// mandatory <see cref="StepMetadata"/>, and whether it derives from
/// <see cref="Steps.SchemaStep{TInput, TOutput}"/> (and therefore supports automatic JSON Schema export).
/// </summary>
public sealed record StepRegistration(
    string LogicalName,
    Type StepType,
    StepMetadata Metadata,
    bool IsSchemaStep);

/// <summary>
/// App-level registry mapping a workflow JSON's <c>stepType</c> logical name to the
/// concrete step subclass and mandatory <see cref="StepMetadata"/> it resolves to. The app REGISTERS
/// which step types are available (typically as a singleton in DI, constructed with its full
/// name-&gt;Type/Metadata map up front -- see <see cref="StepTypeRegistry"/>, the same shape as
/// <c>Shokunin.Workflows.Binding.BinderRegistry</c>); individual workflow definitions DECLARE which
/// logical names they use.
/// </summary>
public interface IStepTypeRegistry
{
    /// <summary>
    /// Resolves a <c>stepType</c> logical name to its registered concrete step <see cref="Type"/>.
    /// An unrecognized name throws immediately (fail-fast), naming the unknown logical name in the
    /// exception message, so a JSON typo in <c>stepType</c> is caught at load time rather than
    /// silently stalling the workflow at run time.
    /// </summary>
    /// <param name="logicalName">The <c>stepType</c> value declared by the workflow JSON.</param>
    /// <returns>The concrete step <see cref="Type"/> registered for it.</returns>
    Type Resolve(string logicalName);

    /// <summary>
    /// Looks up the full <see cref="StepRegistration"/> (type, metadata, and schema capability) for
    /// <paramref name="logicalName"/>, returning <see langword="false"/> if not registered.
    /// </summary>
    bool TryGetRegistration(string logicalName, out StepRegistration? registration);

    /// <summary>
    /// Returns all registered step entries in deterministic ordinal-ignore-case order by logical name.
    /// </summary>
    IReadOnlyCollection<StepRegistration> GetAll();
}
