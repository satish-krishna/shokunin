using Microsoft.Extensions.Logging;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>
/// The log events every IDefinitionStore implementation emits, named once so both provider stores emit
/// the same identity and a test can recognize one without matching on prose.
/// </summary>
/// <remarks>The shared contract suite asserts on VersionRaceLost to prove a concurrent publish really
/// collided and recovered, rather than merely producing versions that a run with no collision at all
/// would have produced too. Matching on the message text instead would make that proof a hostage to
/// wording.</remarks>
public static class DefinitionStoreLog
{
    /// <summary>A publish computed a version another publisher had already taken, and is recomputing.
    /// Debug rather than warning: losing the race is the arbitration working, not a fault.</summary>
    public static readonly EventId VersionRaceLost = new(1000, nameof(VersionRaceLost));
}
