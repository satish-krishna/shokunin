using System;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// App-level registry mapping a workflow JSON's <c>stepType</c> logical name (spec §4.2) to the
/// concrete <c>Switchyard.Workflows.Steps.SchemaStep</c> subclass it resolves to. The app REGISTERS
/// which step types are available (typically as a singleton in DI, constructed with its full
/// name-&gt;Type map up front -- see <see cref="StepTypeRegistry"/>, the same shape as
/// <c>Switchyard.Workflows.Binding.BinderRegistry</c>); individual workflow definitions DECLARE which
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
    /// <returns>The concrete <c>SchemaStep</c> subclass <see cref="Type"/> registered for it.</returns>
    Type Resolve(string logicalName);
}
