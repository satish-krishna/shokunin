namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>The kata-orchestration seam: starts a kata run with a given spec and correlationKey.
/// Implementations must call <c>host.PublishEvent("kata.done", correlationKey, outcome)</c>
/// when the run finishes to resume the parked workflow.</summary>
public interface IKataLauncher
{
    /// <summary>Launch a kata run. The implementation must eventually call
    /// <c>host.PublishEvent("kata.done", correlationKey, KataOutcome.Build(exit, verdict))</c>
    /// to resume the workflow parked on the <c>waitFor</c> step.</summary>
    void Launch(KataRunSpec spec, string correlationKey);
}
