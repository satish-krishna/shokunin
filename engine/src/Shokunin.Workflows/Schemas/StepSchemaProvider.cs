using System;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using Shokunin.Workflows.Json;
using Shokunin.Workflows.Steps;

namespace Shokunin.Workflows.Schemas;

/// <summary>
/// Default <see cref="IStepSchemaProvider"/> implementation: reflects
/// <c>SchemaStep&lt;TInput, TOutput&gt;</c>'s generic arguments off a concrete step
/// <see cref="Type"/>, generates a JSON Schema <see cref="JsonObject"/> for each via .NET's
/// built-in <see cref="JsonSchemaExporter"/> using <see cref="ShokuninJsonOptions.Default"/>, and
/// caches the resulting <see cref="StepSchema"/> by <see cref="Type"/>.
/// </summary>
/// <remarks>
/// Because both <see cref="StepSchemaProvider"/> and <see cref="SchemaStep{TInput, TOutput}"/>
/// share <see cref="ShokuninJsonOptions.Default"/> (global <c>camelCase</c> +
/// <c>JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)</c>),
/// unattributed enums on step DTOs are automatically string-serialized and schema-exported in
/// <c>camelCase</c>. If a CLR enum type or property explicitly overrides to numeric serialization
/// via a custom <c>[JsonConverter]</c>, <see cref="ExporterOptions"/> stamps
/// <c>"x-numeric-enum": true</c> so <see cref="StepSchema.IsRoutingEnumStringSerialized"/> still
/// distinguishes numeric routing enums (rejected at load time) from non-enum properties.
/// </remarks>
public sealed class StepSchemaProvider : IStepSchemaProvider
{
    internal const string NumericEnumExtensionKey = "x-numeric-enum";

    private static readonly JsonSchemaExporterOptions ExporterOptions = new()
    {
        TransformSchemaNode = static (context, schema) =>
        {
            var underlying = Nullable.GetUnderlyingType(context.TypeInfo.Type) ?? context.TypeInfo.Type;
            if (underlying.IsEnum)
            {
                if (schema is JsonObject obj)
                {
                    if (obj["enum"] is null)
                    {
                        obj[NumericEnumExtensionKey] = true;
                    }
                }
                else
                {
                    // Custom converters (e.g. a property-level numeric enum converter) export as
                    // boolean schema `true`; wrap as an object carrying the numeric-enum marker.
                    return new JsonObject { [NumericEnumExtensionKey] = true };
                }
            }

            return schema;
        },
    };

    private readonly ConcurrentDictionary<Type, StepSchema> _cache = new();

    /// <inheritdoc />
    public StepSchema GetSchema(Type stepType)
    {
        ArgumentNullException.ThrowIfNull(stepType);

        return _cache.GetOrAdd(stepType, Generate);
    }

    private static StepSchema Generate(Type stepType)
    {
        var (inputType, outputType) = ResolveSchemaStepGenericArguments(stepType);

        var inputSchema = ExportAsObject(inputType);
        var outputSchema = ExportAsObject(outputType);

        return new StepSchema(inputSchema, outputSchema);
    }

    private static JsonObject ExportAsObject(Type type)
    {
        var node = ShokuninJsonOptions.Default.GetJsonSchemaAsNode(type, ExporterOptions);
        return node as JsonObject ?? new JsonObject();
    }

    /// <summary>
    /// Walks <paramref name="stepType"/>'s base-type chain looking for the closed generic
    /// <c>SchemaStep&lt;TInput, TOutput&gt;</c> and returns its two type arguments. Throws, naming
    /// <paramref name="stepType"/>, when no ancestor is a <c>SchemaStep&lt;,&gt;</c>.
    /// </summary>
    private static (Type Input, Type Output) ResolveSchemaStepGenericArguments(Type stepType)
    {
        for (var current = stepType; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(SchemaStep<,>))
            {
                var genericArguments = current.GetGenericArguments();
                return (genericArguments[0], genericArguments[1]);
            }
        }

        throw new InvalidOperationException(
            $"'{stepType.FullName}' is not a SchemaStep<TInput, TOutput> subtype. " +
            "IStepSchemaProvider.GetSchema only reflects concrete SchemaStep subclasses.");
    }
}
