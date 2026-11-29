using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// Maps the statechart entity's <see cref="JsonObject"/> <c>Data</c> to a <c>text</c>/<c>jsonb</c>
/// column via <c>System.Text.Json</c> round-tripping.
/// </summary>
public sealed class JsonObjectValueConverter : ValueConverter<JsonObject, string>
{
    public JsonObjectValueConverter()
        : base(
            v => v.ToJsonString(),
            v => JsonNode.Parse(v)!.AsObject())
    {
    }
}
