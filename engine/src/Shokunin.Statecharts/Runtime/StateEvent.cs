using Newtonsoft.Json.Linq;

namespace Shokunin.Statecharts.Runtime;

public sealed record StateEvent(string Type, JObject? Payload = null, string? By = null);
