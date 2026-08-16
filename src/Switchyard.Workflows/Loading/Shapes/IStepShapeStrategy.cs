using System.Collections.Generic;

namespace Switchyard.Workflows.Loading.Shapes;

/// <summary>
/// One per-step-shape strategy (foreach container, plain schema leaf/branch, ...) that
/// <see cref="SwitchyardDefinitionLoader.Load"/> dispatches through instead of an inline
/// if/else per shape. <see cref="Handles"/> and <see cref="ChildSteps"/> exist for the future
/// fully-generic dispatch (flattening, strategy selection); <see cref="Load"/> itself still
/// dispatches via an explicit foreach-vs-fallback branch for now.
/// </summary>
internal interface IStepShapeStrategy
{
    bool Handles(StepDefinition step);

    IEnumerable<StepDefinition> ChildSteps(StepDefinition step);

    void ValidateDefinition(LoadContext ctx);

    void Build(StepDefinition step, LoadContext ctx);
}
