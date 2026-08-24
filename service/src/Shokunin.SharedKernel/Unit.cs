namespace Shokunin.SharedKernel;

/// <summary>The payload of a Result that succeeds without returning anything — "it worked, there is
/// nothing to hand back" — so a void-shaped operation still travels through the same Result envelope
/// every other operation uses instead of inventing a second failure channel.</summary>
/// <remarks>Distinct from Shokunin.Modules.Workflows.Infrastructure.Unit, which is a SchemaStep
/// output marker meaning "no write-back to Data". Same name, different job, different layer: that one
/// is consumed by the engine's step machinery and this one by Result, and merging them would drag a
/// module's Infrastructure type into the shared kernel to save a five-line file.</remarks>
public sealed record Unit
{
    public static readonly Unit Value = new();
}
