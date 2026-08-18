using System.Collections.Generic;
using Switchyard.Workflows.Binding;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// The per-<see cref="SwitchyardDefinitionLoader.Load"/>-call state threaded through the
/// <see cref="Shapes.IStepShapeStrategy"/> strategies -- the load-time-resolved binder, the
/// string-id -&gt; int-id map, the in-progress <see cref="WorkflowDefinition"/> being built, the
/// pending unmatched-outcome guards collected as steps are built, and the parsed JSON tree
/// itself (needed by <see cref="Shapes.ForeachStrategy.ValidateDefinition"/> for the whole-tree
/// body-routing check).
/// </summary>
internal sealed class LoadContext
{
    public required string WorkflowId { get; init; }

    public required int WorkflowVersion { get; init; }

    public required IPathBinder Binder { get; init; }

    public required IReadOnlyDictionary<string, int> IdsByStringId { get; init; }

    public required WorkflowDefinition Definition { get; init; }

    public required List<PendingUnmatchedOutcomeGuard> PendingGuards { get; init; }

    public required SwitchyardDefinition Parsed { get; init; }

    /// <summary>
    /// Mutable high-water mark for synthetic (non-JSON-declared) integer step ids -- needed by
    /// <see cref="Shapes.ScheduleStrategy"/>, which builds TWO physical <see cref="WorkflowCore.Models.WorkflowStep"/>s
    /// per JSON <c>schedule</c> block (a <c>WorkflowStep&lt;Sequence&gt;</c> fork PLUS the deferred
    /// <c>WorkflowStep&lt;Schedule&gt;</c> itself), where <see cref="IdsByStringId"/> only ever reserved
    /// ONE flat-list slot for that JSON step (mirroring every other container's 1-id-per-JSON-step
    /// convention). Initialized by <see cref="SwitchyardDefinitionLoader.Load"/> to the total count of
    /// flat-reserved ids (<see cref="IdsByStringId"/>'s own count) -- a namespace strictly ABOVE every
    /// id any strategy could resolve through <see cref="IdsByStringId"/>, so a minted id can never
    /// collide with a JSON-declared step's id. Each strategy that needs a synthetic id reads then
    /// increments this counter (<c>ctx.NextSyntheticId++</c>); <see cref="SwitchyardDefinitionLoader.AppendUnmatchedOutcomeGuards"/>'s
    /// OWN synthetic ids are minted separately (from <c>definition.Steps.Count</c>, read fresh AFTER
    /// every strategy's <c>Build</c> has run), so the two synthetic-id sources never collide with each
    /// other either -- by the time the guard pass runs, every synthetic id any strategy minted during
    /// <c>Build</c> has already landed a real step in <c>Definition.Steps</c>, so <c>Steps.Count</c>
    /// reflects them.
    /// </summary>
    public int NextSyntheticId { get; set; }
}
