using System;
using System.Collections.Concurrent;
using NJsonSchema.NewtonsoftJson.Generation;
using Switchyard.Workflows.Steps;

namespace Switchyard.Workflows.Schemas;

/// <summary>
/// Default <see cref="IStepSchemaProvider"/> implementation: reflects
/// <c>SchemaStep&lt;TInput, TOutput&gt;</c>'s generic arguments off a concrete step
/// <see cref="Type"/>, generates an NJsonSchema <see cref="NJsonSchema.JsonSchema"/> for each, and caches
/// the resulting <see cref="StepSchema"/> by <see cref="Type"/> in a
/// <see cref="ConcurrentDictionary{TKey,TValue}"/> -- same singleton-registry shape as
/// <c>Switchyard.Workflows.Loading.StepTypeRegistry</c>, <c>Switchyard.Workflows.Binding.BinderRegistry</c>,
/// and <c>Switchyard.Workflows.ErrorHandling.StepErrorPolicyStore</c>. <see cref="Steps.SchemaStep{TInput, TOutput}"/>
/// itself is untouched -- this class only REFLECTS over concrete step types, it does not modify or
/// subclass the proven step base.
/// </summary>
/// <remarks>
/// <para>
/// Generates via the <c>NJsonSchema.NewtonsoftJson</c> generator (<see cref="NewtonsoftJsonSchemaGenerator"/>,
/// backed by <see cref="NewtonsoftJsonSchemaGeneratorSettings"/>) rather than NJsonSchema's default
/// System.Text.Json-based generator, so schema generation reasons about the same Newtonsoft contract
/// model (<c>JsonPropertyAttribute</c>, <c>JsonConverterAttribute</c>, <c>DefaultContractResolver</c>)
/// that <c>SchemaStep.WriteOutput</c>'s <c>JObject.FromObject</c>/<c>JToken.FromObject</c> calls use at
/// runtime.
/// </para>
/// <para>
/// <b>Deliberately does NOT register a global <c>StringEnumConverter</c></b> on the shared
/// <see cref="NewtonsoftJsonSchemaGeneratorSettings"/> -- a plain <c>new NewtonsoftJsonSchemaGeneratorSettings()</c>
/// (default, empty <c>SerializerSettings.Converters</c>) is used instead, so generation HONORS each
/// <c>TInput</c>/<c>TOutput</c> DTO's own Newtonsoft enum serialization rather than overriding it. Decompiling
/// <c>NJsonSchema.NewtonsoftJson.Generation.NewtonsoftJsonReflectionService.IsStringEnum</c> confirms it
/// checks <c>SerializerSettings.Converters.OfType&lt;StringEnumConverter&gt;()</c> FIRST (a global
/// converter would force every enum to string, erasing the string-vs-numeric signal) and only falls back,
/// when that list is empty, to checking whether the enum TYPE/PROPERTY itself carries
/// <c>[JsonConverter(typeof(StringEnumConverter))]</c> -- exactly the same attribute-driven contract
/// resolution <c>JObject.FromObject</c>'s Newtonsoft default serializer applies at runtime (see
/// <see cref="StepSchema"/>'s remarks). The result: an attributed enum generates a STRING-typed schema
/// (<c>Enumeration</c> holds string names), an unattributed enum generates an INTEGER-typed schema
/// (<c>Enumeration</c> holds numeric values) -- both cases now genuinely match what the runtime emits,
/// and <see cref="StepSchema.IsRoutingEnumStringSerialized"/> lets a caller (Task 9b) tell which one it
/// got instead of the schema silently lying about it.
/// </para>
/// </remarks>
public sealed class StepSchemaProvider : IStepSchemaProvider
{
    private static readonly NewtonsoftJsonSchemaGeneratorSettings GeneratorSettings = new();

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

        var inputSchema = NewtonsoftJsonSchemaGenerator.FromType(inputType, GeneratorSettings);
        var outputSchema = NewtonsoftJsonSchemaGenerator.FromType(outputType, GeneratorSettings);

        return new StepSchema(inputSchema, outputSchema);
    }

    /// <summary>
    /// Walks <paramref name="stepType"/>'s base-type chain looking for the closed generic
    /// <c>SchemaStep&lt;TInput, TOutput&gt;</c> and returns its two type arguments. Throws, naming
    /// <paramref name="stepType"/>, when no ancestor is a <c>SchemaStep&lt;,&gt;</c> -- the fail-fast
    /// this interface's contract requires for a non-SchemaStep <see cref="Type"/>.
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
