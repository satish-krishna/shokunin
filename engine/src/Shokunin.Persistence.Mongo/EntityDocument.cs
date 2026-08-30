using System;
using MongoDB.Bson.Serialization.Attributes;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// The stored shape of an <see cref="EntityInstance"/> in the <c>entities</c> collection, kept
/// distinct from the runtime domain type the same way the EF adapter's <c>EntityRow</c> is
/// (ADR-0029). <see cref="MongoEntityStore"/> translates between the two.
/// </summary>
/// <remarks>
/// <para>
/// Element names are explicit rather than driver-inferred: without them the domain class IS the
/// persistence schema, and renaming a property silently orphans every stored document instead of
/// failing.
/// </para>
/// <para>
/// <see cref="Data"/> carries its own serializer. The <c>entities</c> collection is not a
/// workflow-core member, so <see cref="ScopedWorkflowDataSerialization.EnsureRegistered"/> (scoped
/// only to <c>WorkflowInstance.Data</c> / <c>Event.EventData</c> / <c>ExecutionPointer.EventData</c>,
/// per ADR-0006) does not cover it. No <c>SerializerBase&lt;object&gt;</c> adapter is needed here the
/// way <see cref="ScopedWorkflowDataSerialization"/> needs one: <see cref="Data"/> is declared
/// <see cref="JObject"/> (not <c>object</c>), so <see cref="JObjectBsonSerializer"/>'s
/// <c>ValueType == typeof(JObject)</c> matches the member's declared type exactly.
/// </para>
/// <para>
/// This type deliberately declares NO member named Id. The MongoDB C# driver's IdMemberConvention
/// maps any member named Id/id/_id onto _id regardless of whether [BsonId] is present, so the
/// rename -- not the removal of an attribute -- is what keeps the caller's domain-meaningful entity
/// id out of _id. The server assigns its own ObjectId for _id, which nothing here reads;
/// [BsonIgnoreExtraElements] is what stops that unmapped element from throwing on deserialization,
/// and is load-bearing rather than tidiness. Uniqueness of entityId is therefore NOT implicit any
/// more: MongoStatechartSchemaInitializer creates the unique index that MongoEntityStore.Create's
/// duplicate-key catch depends on.
/// </para>
/// </remarks>
[BsonIgnoreExtraElements]
public sealed class EntityDocument
{
    [BsonElement("entityId")]
    public string EntityId { get; set; } = string.Empty;

    [BsonElement("entityType")]
    public string EntityType { get; set; } = string.Empty;

    [BsonElement("definitionId")]
    public string DefinitionId { get; set; } = string.Empty;

    [BsonElement("definitionVersion")]
    public int DefinitionVersion { get; set; }

    [BsonElement("createdAt")]
    public DateTime CreatedUtc { get; set; }

    [BsonElement("state")]
    public string State { get; set; } = string.Empty;

    [BsonElement("status")]
    public EntityStatus Status { get; set; }

    [BsonElement("data")]
    [BsonSerializer(typeof(JObjectBsonSerializer))]
    public JObject Data { get; set; } = new();

    [BsonElement("seq")]
    public long Seq { get; set; }

    [BsonElement("closedAt")]
    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>ADR-0035's incomplete-transition mark. Set with the state advance, cleared by
    /// ClearPendingEnter without advancing Seq.</summary>
    public long? PendingEnterSeq { get; set; }
    public DateTimeOffset? PendingEnterSince { get; set; }
}
