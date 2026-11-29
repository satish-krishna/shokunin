using System;
using System.Text.Json.Nodes;

namespace Shokunin.Workflows.Json;

/// <summary>
/// Recursive <see cref="JsonObject"/> merge helper matching Newtonsoft's
/// <c>MergeArrayHandling.Replace</c> semantics while honoring <see cref="JsonNode"/>'s
/// single-parent ownership invariant (cloning every assigned node so <c>source</c> is never
/// mutated or reparented).
/// </summary>
public static class JsonNodeMerge
{
    public static void MergeReplaceArrays(JsonObject target, JsonObject source)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);

        foreach (var (key, value) in source)
        {
            if (value is JsonObject sourceObj && target[key] is JsonObject targetObj)
            {
                MergeReplaceArrays(targetObj, sourceObj);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }
}
