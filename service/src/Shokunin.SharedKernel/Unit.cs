namespace Shokunin.SharedKernel;

/// <summary>The payload of a Result that succeeds without returning anything — "it worked, there is
/// nothing to hand back" — so a void-shaped operation still travels through the same Result envelope
/// every other operation uses instead of inventing a second failure channel.</summary>
public sealed record Unit
{
    public static readonly Unit Value = new();
}
