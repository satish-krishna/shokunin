namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>The specification for a kata run: the task to execute, its working directory,
/// available skills, and resource constraints (turns and timeout).</summary>
public sealed class KataRunSpec
{
    /// <summary>The kata task description (e.g., "refactor this function").</summary>
    public string Task { get; set; } = "";

    /// <summary>The working directory (absolute path) for the kata run.</summary>
    public string Workdir { get; set; } = "";

    /// <summary>The set of skills available to the kata (e.g., ["read", "edit", "bash"]).</summary>
    public string[] Skills { get; set; } = Array.Empty<string>();

    /// <summary>Maximum number of turns the kata may take before hitting the turn cap.</summary>
    public int MaxTurns { get; set; }

    /// <summary>Timeout in seconds: if the run does not complete before this duration,
    /// the kata is terminated and the outcome is "timeout".</summary>
    public int TimeoutSecs { get; set; }
}
