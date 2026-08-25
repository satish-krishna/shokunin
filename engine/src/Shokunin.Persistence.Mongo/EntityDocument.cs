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
/// </remarks>
public sealed class EntityDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    [BsonElement("entityType")]
    public string EntityType { get; set; } = string.Empty;

    [BsonElement("definitionId")]
    public string DefinitionId { get; set; } = string.Empty;

    [BsonElement("definitionVersion")]
    public int DefinitionVersion { get; set; }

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
}
