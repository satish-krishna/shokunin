using System.Text.Json.Nodes;

namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>Helper for building the kata outcome <see cref="JsonObject"/> published via
/// <c>host.PublishEvent("kata.done", ...)</c>. The shape matches the downstream consumer contract:
/// <c>{ "exit": "...", "verdict": { "severity": "...", "recommendedAction": "..." } }</c>.</summary>
public static class KataOutcome
{
    /// <summary>Build the outcome <see cref="JsonObject"/> published on the <c>kata.done</c> event.
    /// The exit codes are: "completed", "budget", "timeout", "turnCap", "cancelled", "error".
    /// The verdict is optional (may be null).</summary>
    public static JsonObject Build(string exit, JsonObject? verdict)
    {
        return new JsonObject
        {
            ["exit"] = exit,
            ["verdict"] = verdict?.DeepClone(),
        };
    }
}
