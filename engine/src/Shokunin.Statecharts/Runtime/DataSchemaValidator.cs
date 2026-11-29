using System;
using System.Buffers;
using System.Linq;
using System.Text.Json.Nodes;
using Corvus.Text.Json;
using CorvusJsonSchema = Corvus.Text.Json.Validator.JsonSchema;

namespace Shokunin.Statecharts.Runtime;

/// <summary>
/// Type-checks entity data against the definition's <c>dataSchema</c> before a write persists.
/// Validation is deliberately OPEN: declared fields are type-checked, but undeclared fields pass
/// through untouched (JSON Schema's default -- open unless <c>additionalProperties: false</c>).
/// A domain need not exhaustively declare every incidental field an activity happens to stash on
/// the entity; <c>dataSchema</c> is a contract for the fields guards route on, not a full schema
/// for the entity's entire data shape.
/// </summary>
public sealed class DataSchemaValidator
{
    private static readonly CorvusJsonSchema.Options OfflineOptions =
        new(allowFileSystemAndHttpResolution: false);

    private readonly CorvusJsonSchema? _schema;

    // A null dataSchema is a deliberate no-op, not a missing-config error: a statechart with no
    // guards referencing data has nothing worth declaring.
    public DataSchemaValidator(JsonObject? dataSchema) =>
        _schema = dataSchema is null
            ? null
            : CorvusJsonSchema.FromText(
                dataSchema.ToJsonString(),
                canonicalUri: $"urn:shokunin:data-schema:{Guid.NewGuid():N}",
                options: OfflineOptions);

    // Validates the RAW, unwrapped entity data -- contrast with TransitionResolver, which wraps
    // the same data as {"data": data} before evaluating a guard. This validator must NOT wrap; the
    // wrap/no-wrap split is the fixed cross-seam convention documented in ADR-0017.
    public void Validate(JsonObject data)
    {
        if (_schema is null) return;

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            data.WriteTo(writer);
        }

        using var collector = JsonSchemaResultsCollector.Create(JsonSchemaResultsLevel.Detailed);
        if (!_schema.Value.Validate(buffer.WrittenMemory, collector))
        {
            var errors = collector.EnumerateResults()
                .Where(r => !r.IsMatch)
                .Select(r => $"{r.GetDocumentEvaluationLocationText()} {r.GetMessageText()}".Trim())
                .Distinct();
            throw new DataValidationException(
                "Entity data violates dataSchema: " + string.Join("; ", errors));
        }
    }
}
