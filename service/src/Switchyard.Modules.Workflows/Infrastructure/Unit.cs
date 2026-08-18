namespace Switchyard.Modules.Workflows.Infrastructure;

/// <summary>Marker output type for a side-effect-only <c>SchemaStep</c> leaf -- signals "no value,
/// no write-back to Data" the way <c>System.Reactive</c>'s <c>Unit</c> does for a side-effecting
/// observable.</summary>
/// <remarks>
/// The task brief asserted this type lives in <c>Switchyard.Workflows.Steps</c> ("confirmed in
/// <c>ParallelMongoPersistenceTests</c>"). That is incorrect: decompiling the built
/// <c>Switchyard.Workflows.Tests.dll</c> shows <c>ParallelMongoPersistenceTests</c>' <c>Unit</c>
/// resolves to <c>Switchyard.Workflows.Tests.Unit</c> -- a private <c>sealed record</c> declared
/// locally in <c>SchemaStepItemModeTests.cs</c>, not a library type. <c>Switchyard.Workflows.Steps</c>
/// (searched directly in source) defines no such type. This module needs the same "discarded
/// output" marker for <see cref="WriteRecordStep"/>, so it is reproduced here, mirroring the
/// library test suite's own pattern, rather than referencing a library type that does not exist.
/// </remarks>
public sealed record Unit
{
    public static readonly Unit Value = new();
}
