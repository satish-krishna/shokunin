using System;
using System.Text.Json;
using Shokunin.Modules.Entities.Domain;

namespace Shokunin.Modules.Entities.Transport;

public sealed class SubmitCommandRequest
{
    /// <summary>The entity, from the route.</summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// The caller's idempotency key, and the id of the command resource this creates. Required: a
    /// server-minted fallback would make the idempotency optional in practice, which defeats it.
    /// </summary>
    public string CommandId { get; set; } = "";

    /// <summary>The statechart event to apply, for example "prd.approved".</summary>
    public string Event { get; set; } = "";

    public JsonElement? Payload { get; set; }
}

public sealed class GetCommandRequest
{
    public string Id { get; set; } = "";
}

/// <summary>
/// The command resource. It deliberately carries neither the fingerprint nor preDispatchSeq: both are
/// internal arbitration state, and exposing the fingerprint would invite clients to compute it
/// themselves and depend on its algorithm.
/// </summary>
public sealed class CommandResponse
{
    public string CommandId { get; set; } = "";
    public string EntityId { get; set; } = "";
    public string Event { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Detail { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? ResolvedUtc { get; set; }

    public static CommandResponse From(CommandRecord r) => new()
    {
        CommandId = r.CommandId,
        EntityId = r.EntityId,
        Event = r.EventType,
        Status = WireStatus(r.Status),
        Detail = r.Detail,
        CreatedUtc = r.CreatedUtc,
        ResolvedUtc = r.ResolvedUtc,
    };

    /// <summary>The wire vocabulary is snake_case and frozen (ROADMAP, Slice 3): pending, applied,
    /// dropped_unhandled, dropped_stale, error. Mapped explicitly rather than by ToString(), and every
    /// member is named with no default arm: the compiler flags an unmapped member (CS8509) the moment
    /// a future CommandStatus member is added without a matching arm here, instead of it silently
    /// acquiring a wire value.</summary>
    private static string WireStatus(CommandStatus status) => status switch
    {
        CommandStatus.Pending => "pending",
        CommandStatus.Applied => "applied",
        CommandStatus.DroppedUnhandled => "dropped_unhandled",
        CommandStatus.DroppedStale => "dropped_stale",
        CommandStatus.Error => "error",
    };
}
