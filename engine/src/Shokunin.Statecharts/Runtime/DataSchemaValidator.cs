using System.Linq;
using Newtonsoft.Json.Linq;
using NJsonSchema;

namespace Shokunin.Statecharts.Runtime;

public sealed class DataSchemaValidator
{
    private readonly JsonSchema? _schema;

    public DataSchemaValidator(JObject? dataSchema) =>
        _schema = dataSchema is null ? null : JsonSchema.FromJsonAsync(dataSchema.ToString()).GetAwaiter().GetResult();

    public void Validate(JObject data)
    {
        if (_schema is null) return;
        var errors = _schema.Validate(data);   // NJsonSchema: ICollection<ValidationError>; open unless additionalProperties:false
        if (errors.Count > 0)
            throw new DataValidationException(
                "Entity data violates dataSchema: " + string.Join("; ", errors.Select(e => $"{e.Path} {e.Kind}")));
    }
}
