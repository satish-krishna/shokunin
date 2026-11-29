using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// Configures <c>WorkflowCore.Persistence.EntityFramework</c>'s internal Newtonsoft.Json
/// serializer (via its public <c>configureSerializer</c> hook introduced in 3.22.0) to round-trip
/// <see cref="System.Text.Json.Nodes.JsonNode"/> trees (<see cref="JsonObject"/>,
/// <see cref="JsonArray"/>, <see cref="JsonValue"/>) natively as unescaped JSON inside a
/// <c>{"$type":"...","v":&lt;raw json&gt;}</c> envelope, and enforces a strict
/// <see cref="ISerializationBinder"/> allow-list closing <c>workflow-core#1280</c>.
/// </summary>
/// <remarks>
/// <para>
/// Why a contract resolver + write-only converter instead of a plain bidirectional
/// <see cref="JsonConverter"/>: <c>WorkflowCore.Persistence.EntityFramework</c>'s
/// <c>ExtensionMethods</c> invokes non-generic <c>JsonConvert.DeserializeObject(string, settings)</c>
/// with <c>TypeNameHandling.All</c>, which passes <c>objectType == null</c> at the root.
/// Newtonsoft resolves <c>$type</c> to <see cref="JsonObject"/> and enters
/// <c>CreateObject</c> on the type's contract rather than consulting root converters; overriding
/// <see cref="DefaultContractResolver.CreateContract"/> with a <see cref="JsonObjectContract"/>
/// whose <see cref="JsonObjectContract.OverrideCreator"/> reads the raw <c>"v"</c>
/// <see cref="JToken"/> handles root and nested <see cref="JsonNode"/> values identically with
/// zero string double-escaping.
/// </para>
/// </remarks>
public static class WorkflowCoreJsonNodeSerializer
{
    public static void Configure(JsonSerializerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.SerializationBinder = AllowListSerializationBinder.Instance;
        settings.ContractResolver = JsonNodeContractResolver.Instance;
        settings.Converters.Add(JsonNodeWriteConverter.Instance);
    }

    private sealed class JsonNodeWriteConverter : JsonConverter
    {
        public static readonly JsonNodeWriteConverter Instance = new();

        public override bool CanRead => false;
        public override bool CanWrite => true;

        public override bool CanConvert(Type objectType) =>
            typeof(JsonNode).IsAssignableFrom(objectType);

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        {
            if (value is not JsonNode node)
            {
                writer.WriteNull();
                return;
            }

            // JsonValue's concrete runtime subtypes (JsonValueOfElement, JsonValueCustomized<T>)
            // are internal; always stamp a public System.Text.Json.Nodes type name.
            var publicType = node switch
            {
                JsonObject => typeof(JsonObject),
                JsonArray => typeof(JsonArray),
                _ => typeof(JsonNode),
            };

            writer.WriteStartObject();
            writer.WritePropertyName("$type");
            writer.WriteValue($"{publicType.FullName}, {publicType.Assembly.GetName().Name}");
            writer.WritePropertyName("v");
            writer.WriteRawValue(node.ToJsonString());
            writer.WriteEndObject();
        }

        public override object? ReadJson(
            JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer) =>
            throw new NotSupportedException("Deserialization is handled by JsonNodeContractResolver.");
    }

    private sealed class JsonNodeContractResolver : DefaultContractResolver
    {
        public static readonly JsonNodeContractResolver Instance = new();

        protected override JsonContract CreateContract(Type objectType)
        {
            if (!typeof(JsonNode).IsAssignableFrom(objectType))
            {
                return base.CreateContract(objectType);
            }

            var contract = CreateObjectContract(objectType);
            contract.Properties.Clear();
            contract.CreatorParameters.Clear();
            contract.CreatorParameters.Add(new Newtonsoft.Json.Serialization.JsonProperty
            {
                PropertyName = "v",
                PropertyType = typeof(JToken),
                Readable = true,
                Writable = true,
            });
            contract.OverrideCreator = static args =>
            {
                if (args.Length != 1 || args[0] is not JToken token || token.Type == JTokenType.Null)
                {
                    return null!;
                }

                return JsonNode.Parse(token.ToString(Formatting.None))!;
            };
            return contract;
        }
    }

    /// <summary>
    /// Strict deserialization allow-list for <c>TypeNameHandling.All</c> (closes
    /// <c>workflow-core#1280</c>). Rejects disallowed assemblies before invoking
    /// <see cref="DefaultSerializationBinder.BindToType"/> and recursively validates every
    /// resolved type (including generic type arguments and array element types).
    /// </summary>
    internal sealed class AllowListSerializationBinder : ISerializationBinder
    {
        public static readonly AllowListSerializationBinder Instance = new();

        private static readonly DefaultSerializationBinder Inner = new();

        private static readonly HashSet<string> AllowedAssemblies = new(StringComparer.OrdinalIgnoreCase)
        {
            "System.Text.Json",
            "WorkflowCore",
            "System.Private.CoreLib",
            "mscorlib",
            "System.Runtime",
            "System.Collections",
            "netstandard",
        };

        private static readonly HashSet<Type> AllowedPrimitiveTypes =
        [
            typeof(object),
            typeof(string),
            typeof(bool),
            typeof(byte),
            typeof(sbyte),
            typeof(short),
            typeof(ushort),
            typeof(int),
            typeof(uint),
            typeof(long),
            typeof(ulong),
            typeof(float),
            typeof(double),
            typeof(decimal),
            typeof(DateTime),
            typeof(DateTimeOffset),
            typeof(TimeSpan),
            typeof(Guid),
        ];

        private static readonly HashSet<Type> AllowedGenericDefinitions =
        [
            typeof(Nullable<>),
            typeof(List<>),
            typeof(Dictionary<,>),
            typeof(HashSet<>),
            typeof(Queue<>),
        ];

        public Type BindToType(string? assemblyName, string typeName)
        {
            if (assemblyName is not null)
            {
                var simpleAssemblyName = assemblyName.Split(',')[0].Trim();
                if (!AllowedAssemblies.Contains(simpleAssemblyName))
                {
                    throw new JsonSerializationException(
                        $"Type '{typeName}, {assemblyName}' is not permitted by WorkflowCoreJsonNodeSerializer's allow-list.");
                }
            }

            var resolved = Inner.BindToType(assemblyName, typeName);
            if (!IsAllowedType(resolved))
            {
                throw new JsonSerializationException(
                    $"Type '{resolved.FullName}' is not permitted by WorkflowCoreJsonNodeSerializer's allow-list.");
            }

            return resolved;
        }

        public void BindToName(Type serializedType, out string? assemblyName, out string? typeName)
        {
            Inner.BindToName(serializedType, out assemblyName, out typeName);
        }

        private static bool IsAllowedType(Type type)
        {
            if (type.IsArray)
            {
                return type.GetArrayRank() == 1 && IsAllowedType(type.GetElementType()!);
            }

            if (AllowedPrimitiveTypes.Contains(type))
            {
                return true;
            }

            if (typeof(JsonNode).IsAssignableFrom(type))
            {
                return true;
            }

            if (type.Namespace is not null
                && (type.Namespace == "WorkflowCore" || type.Namespace.StartsWith("WorkflowCore.", StringComparison.Ordinal))
                && string.Equals(type.Assembly.GetName().Name, "WorkflowCore", StringComparison.Ordinal))
            {
                if (!type.IsGenericType)
                {
                    return true;
                }

                foreach (var arg in type.GetGenericArguments())
                {
                    if (!IsAllowedType(arg))
                    {
                        return false;
                    }
                }

                return true;
            }

            if (type.IsGenericType && AllowedGenericDefinitions.Contains(type.GetGenericTypeDefinition()))
            {
                foreach (var arg in type.GetGenericArguments())
                {
                    if (!IsAllowedType(arg))
                    {
                        return false;
                    }
                }

                return true;
            }

            return false;
        }
    }
}
