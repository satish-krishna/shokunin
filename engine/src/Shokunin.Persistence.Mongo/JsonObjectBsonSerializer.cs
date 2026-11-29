using System.Text.Json.Nodes;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// Round-trips a <see cref="System.Text.Json.Nodes.JsonObject"/> through BSON. MongoDB.Driver has
/// no built-in serializer for <see cref="JsonObject"/> (it is a JSON tree, not a POCO with
/// reflectable properties).
/// </summary>
/// <remarks>
/// <para>
/// In Shokunin, this serializer is wrapped by <see cref="ScopedWorkflowDataSerialization"/>'s
/// internal <c>ObjectAsJsonObjectSerializer</c> adapter and scoped to <c>WorkflowInstance.Data</c>,
/// <c>Event.EventData</c>, and <c>ExecutionPointer.EventData</c> ONLY, via <c>BsonClassMap</c>
/// member serializers -- never touching the process-wide
/// <c>BsonDefaults.DynamicDocumentSerializer</c> default.
/// </para>
/// <para>
/// Implements <see cref="IBsonPolymorphicSerializer"/> (IsDiscriminatorCompatibleWithObjectSerializer
/// = true) so that if this serializer is ever looked up via
/// <c>BsonSerializer.LookupSerializer(typeof(JsonObject))</c> while resolving an object-typed value
/// that carries a "_t" discriminator, MongoDB.Driver's ObjectSerializer delegates straight to
/// <see cref="Deserialize"/> rather than expecting its own generic "{ _t: ..., _v: &lt;value&gt; }"
/// envelope.
/// </para>
/// </remarks>
public sealed class JsonObjectBsonSerializer : SerializerBase<JsonObject>, IBsonPolymorphicSerializer
{
    public bool IsDiscriminatorCompatibleWithObjectSerializer => true;

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, JsonObject value)
    {
        if (value is null)
        {
            context.Writer.WriteNull();
            return;
        }

        var document = BsonDocument.Parse(value.ToJsonString());
        BsonDocumentSerializer.Instance.Serialize(context, args, document);
    }

    public override JsonObject Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        if (context.Reader.GetCurrentBsonType() == BsonType.Null)
        {
            context.Reader.ReadNull();
            return null!;
        }

        var document = BsonDocumentSerializer.Instance.Deserialize(context, args);

        // Strip the leading "_t" discriminator element if present (discriminator convention only
        // peeks "_t" via a reader bookmark rather than consuming it).
        if (document.ElementCount > 0 && document.GetElement(0).Name == "_t")
        {
            document.RemoveAt(0);
        }

        return JsonNode.Parse(document.ToJson())!.AsObject();
    }
}
