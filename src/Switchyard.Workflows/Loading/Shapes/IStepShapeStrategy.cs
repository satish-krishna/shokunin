using System.Collections.Generic;

namespace Switchyard.Workflows.Loading.Shapes;

/// <summary>
/// One per-step-shape strategy (foreach container, plain schema leaf/branch, ...) that
/// <see cref="SwitchyardDefinitionLoader.Load"/> dispatches through instead of an inline
/// if/else per shape. The loader dispatches every step to the first strategy in its list
/// whose <see cref="Handles"/> returns true; the orchestrator's flatten/validate/build loops
/// name no shape.
/// </summary>
internal interface IStepShapeStrategy
{
    /// <summary>
    /// Returns true when this strategy owns the given step's shape.
    /// </summary>
    /// <remarks>
    /// Dispatch precedence is list order: the loader tries strategies in the order they appear
    /// in its list and takes the first whose <see cref="Handles"/> returns true.
    /// <see cref="SchemaStepStrategy"/>'s <see cref="Handles"/> is always true (the fallback),
    /// so it must remain last in the list; a new strategy must be inserted before it, or it will
    /// never run. There is no ambiguity assertion — this is deliberate, to preserve existing
    /// diagnostics.
    /// </remarks>
    bool Handles(StepDefinition step);

    /// <summary>
    /// Returns the nested body step definitions this shape contributes to the flat id space.
    /// </summary>
    /// <remarks>
    /// The orchestrator does not recurse — it flattens only one level. For v1 container shapes
    /// (foreach) this is the direct <c>Do</c> body. A future genuinely-nested container (e.g. a
    /// container inside another container's body) must have <see cref="ChildSteps"/> return the
    /// fully-flattened descendant set, and its <see cref="Build"/> build all those descendants,
    /// to compensate.
    /// </remarks>
    IEnumerable<StepDefinition> ChildSteps(StepDefinition step);

    void ValidateDefinition(LoadContext ctx);

    void Build(StepDefinition step, LoadContext ctx);
}
