using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Switchyard.Workflows.Persistence;

/// <summary>
/// Round-trips a Newtonsoft <see cref="JObject"/> through BSON. Ported from
/// <c>D:\Repos\workflow-binding-spike\src\WorkflowBinding.Spike\Serialization\JObjectBsonSerializer.cs</c>,
/// unchanged in mechanism. MongoDB.Driver has no built-in serializer for <see cref="JObject"/> (it is
/// a JSON tree, not a POCO with reflectable properties).
/// </summary>
/// <remarks>
/// <para>
/// In Switchyard, this serializer is wrapped by <see cref="ScopedWorkflowDataSerialization"/>'s
/// internal <c>ObjectAsJObjectSerializer</c> adapter and scoped to <c>WorkflowInstance.Data</c>
/// ONLY, via a <c>BsonClassMap</c> member serializer -- unlike the spike's global
/// <c>BsonDefaults.DynamicDocumentSerializer</c> swap variant, Switchyard never touches that
/// process-wide default. See <see cref="ScopedWorkflowDataSerialization"/> for the full mechanism.
/// Both <see cref="Serialize"/> and <see cref="Deserialize"/> below are exercised on the wire under
/// the scoped registration (unlike the spike's global variant, where write went through
/// WorkflowCore.Persistence.MongoDB's own <c>DataObjectSerializer</c> Newtonsoft-text fallback): the
/// scoped member serializer bypasses that fallback entirely for the <c>Data</c> field.
/// </para>
/// <para>
/// Implements <see cref="IBsonPolymorphicSerializer"/> (IsDiscriminatorCompatibleWithObjectSerializer
/// = true) so that if this serializer is ever looked up via
/// <c>BsonSerializer.LookupSerializer(typeof(JObject))</c> while resolving an object-typed value that
/// DOES carry a "_t" discriminator, MongoDB.Driver's ObjectSerializer delegates straight to
/// <see cref="Deserialize"/> rather than expecting its own generic "{ _t: ..., _v: &lt;value&gt; }"
/// envelope, which this type does not produce.
/// </para>
///
/// Known lossy BSON edges (ported finding, unchanged):
///  - Dates: a JToken of type Date is written as a plain ISO-8601 *string* (JObject's own
///    ToString does not emit Mongo's `$date` extended-JSON wrapper), so it round-trips back as a
///    JTokenType.String, not JTokenType.Date. The text value is preserved; the JToken type is not.
///  - Numeric widening: BSON only has Int32/Int64/Double/Decimal128. A JSON integer literal is
///    parsed by Mongo's extended-JSON reader as Int32 if it fits, else Int64. Newtonsoft normalizes
///    integers back to long on JObject.Parse, so small/ordinary integers are unaffected; values at
///    the Int64/Decimal128 boundary can shift representation.
///  - Empty objects/arrays round-trip faithfully (BsonDocument.Parse/ToJson preserve them).
///  - `_t` stripping: <see cref="Deserialize"/> strips a leading "_t" element if present, because a
///    discriminator convention only PEEKS "_t" (via a reader bookmark) rather than consuming it, so
///    a discriminator-bearing document would otherwise leak a stray "_t" key into the reconstructed
///    JObject. If a payload legitimately has a top-level property literally named "_t" in a
///    discriminator-bearing shape, it collides with this mechanism -- a real, documented gotcha, not
///    something this serializer can safely disambiguate.
/// </remarks>
public sealed class JObjectBsonSerializer : SerializerBase<JObject>, IBsonPolymorphicSerializer
{
    public bool IsDiscriminatorCompatibleWithObjectSerializer => true;

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, JObject value)
    {
        if (value is null)
        {
            context.Writer.WriteNull();
            return;
        }

        var document = BsonDocument.Parse(value.ToString(Formatting.None));
        BsonDocumentSerializer.Instance.Serialize(context, args, document);
    }

    public override JObject Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        if (context.Reader.GetCurrentBsonType() == BsonType.Null)
        {
            context.Reader.ReadNull();
            return null!;
        }

        var document = BsonDocumentSerializer.Instance.Deserialize(context, args);

        // Strip the leading "_t" discriminator element that
        // WorkflowCore.Persistence.MongoDB.Services.DataObjectSerializer stamps onto the document
        // when Data is stored polymorphically; see remarks above.
        if (document.ElementCount > 0 && document.GetElement(0).Name == "_t")
        {
            document.RemoveAt(0);
        }

        return JObject.Parse(document.ToJson());
    }
}
