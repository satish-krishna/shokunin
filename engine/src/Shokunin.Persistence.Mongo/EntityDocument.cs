using System;
using System.Text.Json.Nodes;
using MongoDB.Bson.Serialization.Attributes;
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
/// <see cref="Data"/> carries its own serializer (<see cref="JsonObjectBsonSerializer"/>). The
/// <c>entities</c> collection is not a workflow-core member, so
/// <see cref="ScopedWorkflowDataSerialization.EnsureRegistered"/> does not cover it.
/// </para>
/// <para>
/// This type deliberately declares NO member named Id. The MongoDB C# driver's IdMemberConvention
/// maps any member named Id/id/_id onto _id regardless of whether [BsonId] is present, so the
/// rename -- not the removal of an attribute -- is what keeps the caller's domain-meaningful entity
/// id out of _id.
/// </para>
/// </remarks>
[BsonIgnoreExtraElements]
public sealed class EntityDocument
{
    [BsonElement("entityId")]
    public string EntityId { get; set; } = string.Empty;

    [BsonElement("parentId")]
    public string? ParentId { get; set; }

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
    [BsonSerializer(typeof(JsonObjectBsonSerializer))]
    public JsonObject Data { get; set; } = new();

    [BsonElement("seq")]
    public long Seq { get; set; }

    [BsonElement("closedAt")]
    public DateTimeOffset? ClosedAt { get; set; }
}
