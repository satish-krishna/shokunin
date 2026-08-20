using System;

namespace Shokunin.Statecharts.Runtime;

public sealed record TransitionRecord(
    string EntityId, long Seq, string From, string Event, string? Guard, string To, string? By, DateTimeOffset At);
