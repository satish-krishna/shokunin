using System;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// The stored shape of one <see cref="TransitionRecord"/> in the append-only <c>transition_log</c>
/// collection, kept distinct from the runtime domain type the same way the EF adapter's
/// <c>TransitionLogRow</c> is (ADR-0029). <see cref="MongoEntityStore"/> translates between the two.
/// </summary>
/// <remarks>
/// Element names are explicit rather than driver-inferred, so a domain property rename can never
/// silently change a stored element name. <see cref="Id"/> stores the record's domain-minted
/// <see cref="PseudoKey"/> as <c>_id</c>: Mongo only generates an <c>ObjectId</c> for a document that
/// arrives without one, so supplying the key here keeps identity domain-owned and gives the EF
/// adapter's <c>TransitionLogRow.Id</c> the same value. <c>GuidRepresentation.Standard</c> is
/// explicit because the driver refuses to serialize a bare <see cref="Guid"/> without one, and
/// Standard is the portable representation.
/// </remarks>
public sealed class TransitionDocument
{
    [BsonId]
    [BsonGuidRepresentation(GuidRepresentation.Standard)]
    public Guid Id { get; set; }

    [BsonElement("entityId")]
    public string EntityId { get; set; } = string.Empty;

    [BsonElement("seq")]
    public long Seq { get; set; }

    [BsonElement("from")]
    public string From { get; set; } = string.Empty;

    // "event" is a C# keyword, so the property is Event; the stored element name is "event".
    [BsonElement("event")]
    public string Event { get; set; } = string.Empty;

    [BsonElement("guard")]
    public string? Guard { get; set; }

    [BsonElement("to")]
    public string To { get; set; } = string.Empty;

    [BsonElement("by")]
    public string? By { get; set; }

    [BsonElement("at")]
    public DateTimeOffset At { get; set; }
}
