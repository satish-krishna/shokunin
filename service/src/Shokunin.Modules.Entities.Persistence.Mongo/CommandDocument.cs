using System;
using MongoDB.Bson.Serialization.Attributes;

namespace Shokunin.Modules.Entities.Persistence.Mongo;

/// <summary>
/// The stored shape of a command, kept distinct from the domain record the same way PgCommandStore's
/// CommandRow is (ADR-0029). Element names are explicit rather than driver-inferred: without them the
/// domain type IS the persistence schema, and renaming a property silently orphans every stored
/// document instead of failing. Every Mongo document type in this repository follows this same
/// explicit-mapping pattern, enforced by <c>MongoDocumentMappingTests</c> (issue #55).
/// </summary>
/// <remarks>
/// The _id is the client-supplied command id, never an ObjectId -- SK0007 fails the build on a member
/// typed MongoDB.Bson.ObjectId, and identity here genuinely belongs to the caller. That also makes
/// _id's own implicit uniqueness the duplicate arbiter, so no separate unique index is needed for
/// correctness; the initializer's index is on entityId, for reads.
/// </remarks>
public sealed class CommandDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    [BsonElement("entityId")]
    public string EntityId { get; set; } = string.Empty;

    [BsonElement("eventType")]
    public string EventType { get; set; } = string.Empty;

    [BsonElement("fingerprint")]
    public string Fingerprint { get; set; } = string.Empty;

    [BsonElement("preDispatchSeq")]
    public long PreDispatchSeq { get; set; }

    [BsonElement("status")]
    public string Status { get; set; } = string.Empty;

    [BsonElement("detail")]
    public string? Detail { get; set; }

    [BsonElement("createdUtc")]
    public DateTime CreatedUtc { get; set; }

    [BsonElement("resolvedUtc")]
    public DateTime? ResolvedUtc { get; set; }

    /// <summary>When the current InFlight claim was taken, or null when the row has never been
    /// claimed. Internal to TryClaim/Resolve's arbitration -- not part of CommandRecord and never
    /// reaches the wire.</summary>
    [BsonElement("claimedUtc")]
    public DateTime? ClaimedUtc { get; set; }

    [BsonElement("payloadJson")]
    public string? PayloadJson { get; set; }

    [BsonElement("actor")]
    public string? Actor { get; set; }
}
