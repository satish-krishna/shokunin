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
}
