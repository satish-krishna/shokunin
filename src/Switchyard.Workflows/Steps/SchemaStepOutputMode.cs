namespace Switchyard.Workflows.Steps;

/// <summary>
/// Where a <see cref="SchemaStep{TInput,TOutput}"/> writes its output.
/// <c>Document</c> is the default and only non-loop mode (write at OutputPath, or merge at root).
/// <c>Discarded</c> suppresses the write entirely — used for side-effect-only foreach body steps,
/// so a body never mutates the shared workflow Data (which would race under RunParallel).
/// <c>Collected</c> (per-item write-back into a result array) is RESERVED for a future version and
/// is not implemented in v1; the loader never sets it. See the ForEach loader port design's
/// "Forward compatibility" section.
/// </summary>
public enum SchemaStepOutputMode
{
    Document,
    Discarded,
    Collected,
}
