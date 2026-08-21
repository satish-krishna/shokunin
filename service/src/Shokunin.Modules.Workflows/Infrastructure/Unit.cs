namespace Shokunin.Modules.Workflows.Infrastructure;

/// <summary>Marker output type for a side-effect-only <c>SchemaStep</c> leaf -- signals "no value,
/// no write-back to Data" the way <c>System.Reactive</c>'s <c>Unit</c> does for a side-effecting
/// observable.</summary>
/// <remarks>
/// The task brief asserted this type lives in <c>Shokunin.Workflows.Steps</c> ("confirmed in
/// <c>ParallelMongoPersistenceTests</c>"). That is incorrect: decompiling the built
/// <c>Shokunin.Workflows.Tests.dll</c> shows <c>ParallelMongoPersistenceTests</c>' <c>Unit</c>
/// resolves to <c>Shokunin.Workflows.Tests.Unit</c> -- a private <c>sealed record</c> declared
/// locally in <c>SchemaStepItemModeTests.cs</c>, not a library type. <c>Shokunin.Workflows.Steps</c>
/// (searched directly in source) defines no such type. This module needs the same "discarded
/// output" marker for its side-effect-only leaf steps (<c>NoopRouteStep</c>,
/// <c>RecordEscalationStep</c>, <c>RecordRemediationStep</c>), so it is reproduced here, mirroring
/// the library test suite's own pattern, rather than referencing a library type that does not exist.
/// </remarks>
public sealed record Unit
{
    public static readonly Unit Value = new();
}
