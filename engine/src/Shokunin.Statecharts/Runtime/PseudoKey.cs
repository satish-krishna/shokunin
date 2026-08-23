using System;

namespace Shokunin.Statecharts.Runtime;

/// <summary>
/// A domain-minted identity. The value is created by the code that mints the record, never handed
/// back by the database: no auto-increment column, no server-generated <c>ObjectId</c>. A record
/// therefore has its full identity before any store has seen it, and identity is one value across
/// every provider rather than a different store-assigned type per adapter.
/// </summary>
/// <remarks>
/// Lives here, beside <see cref="EntityInstance"/> and <see cref="TransitionRecord"/>, rather than in
/// a shared kernel: <c>Shokunin.SharedKernel</c> is a service assembly and ADR-0001 forbids the engine
/// from referencing the service, and it deliberately does not live in
/// <c>Shokunin.Persistence.Abstractions</c> -- identity originating in the persistence layer is the
/// very thing this type rejects.
/// </remarks>
public readonly record struct PseudoKey(Guid Value)
{
    public static PseudoKey New() => new(Guid.NewGuid());

    public override string ToString() => Value.ToString();
}
