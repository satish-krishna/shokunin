using System;

namespace Shokunin.Statecharts.Runtime;

/// <summary>
/// One entry in an entity's append-only transition log. <paramref name="Id"/> is a domain-minted
/// <see cref="PseudoKey"/>, not a store-assigned key, so every provider persists the same identity
/// and none of them invents one.
/// </summary>
public sealed record TransitionRecord(
    PseudoKey Id, string EntityId, long Seq, string From, string Event, string? Guard, string To, string? By,
    DateTimeOffset At);
