using System;
using System.Globalization;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Scales a "wait for the system to finish" deadline by an environment-provided factor. Every
/// deadline in this project was tuned by running on a developer workstation; a 2-core CI runner is
/// materially slower, so a poll that reliably finishes in 20s locally can still be legitimately
/// in-flight past that mark on CI -- not broken, just slower. The scale is an environment variable
/// rather than a hardcoded CI check so a developer can reproduce a CI-only timeout locally by
/// setting it, without needing to fake being "on CI".
/// </summary>
internal static class TestTimeouts
{
    private static readonly double Scale = ReadScale();

    private static double ReadScale()
    {
        var raw = Environment.GetEnvironmentVariable("SHOKUNIN_TEST_TIMEOUT_SCALE");
        // Defensive parsing: a missing, empty, or unparseable value means 1.0 -- a test helper that
        // throws on a malformed environment variable is its own outage. A value below 1.0 clamps to
        // 1.0: this helper only ever widens a completion deadline, never narrows one below what it
        // was tuned for.
        // InvariantCulture on purpose: the value comes from a workflow file or a shell, not from a
        // user's locale, so "1.5" must parse the same on a machine whose decimal separator is a comma.
        if (string.IsNullOrWhiteSpace(raw)
            || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return 1.0;
        }

        return parsed < 1.0 ? 1.0 : parsed;
    }

    /// <summary>Scales a deadline that means "wait for the system to finish". Never use this for a
    /// window that asserts something did NOT happen, and never for a domain timing the scenario is
    /// measuring.</summary>
    public static TimeSpan ToFinish(TimeSpan budget) => budget * Scale;
}
