namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>Bound from the top-level "Kata" configuration section (a sibling of "Workflows", not
/// nested under it). Read LAZILY by <see cref="InProcessKataLauncher"/> at <c>Launch</c> time via
/// <c>IOptions&lt;KataOptions&gt;</c> -- never eagerly at DI registration -- so the host boots even
/// when this section is entirely absent, which is true of every test that never routes through
/// <c>kata-launch</c> at runtime.</summary>
public sealed class KataOptions
{
    /// <summary>Path to the kata binary/script to spawn -- an absolute path, or one resolvable on
    /// PATH. Empty by default. An empty path is a DEFINED launch failure (InProcessKataLauncher
    /// publishes an "error" outcome), never a throw or a hang.</summary>
    public string BinaryPath { get; set; } = "";

    /// <summary>Optional base directory. When set and a run's <c>KataRunSpec.Workdir</c> is a
    /// relative path, the two are combined; unused when empty or when the spec's Workdir is
    /// already rooted (the common case -- callers seed an absolute workdir).</summary>
    public string Workdir { get; set; } = "";
}
