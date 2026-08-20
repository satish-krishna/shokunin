using System.Linq;
using Newtonsoft.Json.Linq;
using NJsonSchema;

namespace Shokunin.Statecharts.Runtime;

/// <summary>
/// Type-checks entity data against the definition's <c>dataSchema</c> before a write persists.
/// Validation is deliberately OPEN: declared fields are type-checked, but undeclared fields pass
/// through untouched (NJsonSchema's default -- open unless <c>additionalProperties: false</c>).
/// A domain need not exhaustively declare every incidental field an activity happens to stash on
/// the entity; <c>dataSchema</c> is a contract for the fields guards route on, not a full schema
/// for the entity's entire data shape.
/// </summary>
public sealed class DataSchemaValidator
{
    private readonly JsonSchema? _schema;

    // A null dataSchema is a deliberate no-op, not a missing-config error: a statechart with no
    // guards referencing data has nothing worth declaring.
    public DataSchemaValidator(JObject? dataSchema) =>
        _schema = dataSchema is null ? null : JsonSchema.FromJsonAsync(dataSchema.ToString()).GetAwaiter().GetResult();

    // Validates the RAW, unwrapped entity data -- contrast with TransitionResolver, which wraps
    // the same data as {"data": data} before evaluating a guard. This validator must NOT wrap; the
    // wrap/no-wrap split is the fixed cross-seam convention documented in ADR-0017.
    public void Validate(JObject data)
    {
        if (_schema is null) return;
        var errors = _schema.Validate(data);   // NJsonSchema: ICollection<ValidationError>; open unless additionalProperties:false
        if (errors.Count > 0)
            throw new DataValidationException(
                "Entity data violates dataSchema: " + string.Join("; ", errors.Select(e => $"{e.Path} {e.Kind}")));
    }
}
