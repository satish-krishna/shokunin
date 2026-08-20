using Newtonsoft.Json.Linq;

namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>Helper for building the kata outcome JObject published via <c>host.PublishEvent("kata.done", ...)</c>.
/// The shape matches the downstream consumer contract: <c>{ "exit": "...", "verdict": { "severity": "...", "recommendedAction": "..." } }</c>.</summary>
public static class KataOutcome
{
    /// <summary>Build the outcome JObject published on the <c>kata.done</c> event.
    /// The exit codes are: "completed", "budget", "timeout", "turnCap", "cancelled", "error".
    /// The verdict is optional (may be null); when present, it contains triage info:
    /// <c>{ "severity": "...", "recommendedAction": "..." }</c>.</summary>
    public static JObject Build(string exit, JObject? verdict)
    {
        var outcome = new JObject
        {
            ["exit"] = exit,
            ["verdict"] = verdict == null ? (JToken)JValue.CreateNull() : verdict,
        };
        return outcome;
    }
}
