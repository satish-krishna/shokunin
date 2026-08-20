namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>Maps kata's frozen exit-code contract to the outcome-enum string published on
/// <c>kata.done</c> (see <see cref="KataOutcome"/>). Pure and side-effect-free so it is
/// unit-testable in isolation, without spawning a process or a workflow host.</summary>
public static class KataExitCodeMapper
{
    /// <summary>0=completed, 122=budget, 124=timeout, 125=turnCap, 130=cancelled. Anything else
    /// -- including a process that could never be started, which the caller maps through this
    /// same table by treating that case as if the exit code were unrecognized -- is "error".</summary>
    public static string Map(int exitCode) => exitCode switch
    {
        0 => "completed",
        122 => "budget",
        124 => "timeout",
        125 => "turnCap",
        130 => "cancelled",
        _ => "error",
    };
}
