using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// Maps the statechart entity's <see cref="JObject"/> <c>Data</c> to a <c>text</c>/<c>jsonb</c>
/// column via Json.NET round-tripping -- the same "no custom serializer needed on the EF side"
/// approach the ADR-0021 spike already proved for workflow-core's own <c>JObject</c> Data through
/// the EF providers.
/// </summary>
public sealed class JObjectValueConverter : ValueConverter<JObject, string>
{
    public JObjectValueConverter()
        : base(
            v => v.ToString(Formatting.None),
            v => JObject.Parse(v))
    {
    }
}
