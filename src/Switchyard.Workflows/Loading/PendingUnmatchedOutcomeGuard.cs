using System.Collections.Generic;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// One branching step (already built, with its value-matching <see cref="ValueOutcome"/>s
/// already wired) that declared NO <see cref="StepDefinition.Default"/> -- collected by
/// <see cref="SchemaStepBuilder.BuildBranchOutcomes"/> and consumed once, after every JSON-declared step has been
/// built, by <see cref="SwitchyardDefinitionLoader.AppendUnmatchedOutcomeGuards"/>.
/// </summary>
/// <param name="OriginStep">The already-built <see cref="WorkflowStep"/> to append the catch-all onto.</param>
/// <param name="ExplicitValues">
/// The SAME <see cref="HashSet{T}"/> instance <see cref="SchemaStepBuilder.BuildBranchOutcomes"/> populated while
/// building <paramref name="OriginStep"/>'s value-matching outcomes -- captured by reference into
/// the guard's <see cref="ExpressionOutcome{TData}"/> predicate exactly like the native
/// <c>default</c> fallback's own predicate does (see <see cref="SwitchyardDefinitionLoader"/>'s remarks).
/// </param>
/// <param name="OriginStepId">The origin step's JSON id -- for the guard's diagnostic message.</param>
/// <param name="OutcomeFromExpression">The origin step's raw <c>outcomeFrom</c> -- ditto.</param>
internal sealed record PendingUnmatchedOutcomeGuard(
    WorkflowStep OriginStep, HashSet<object> ExplicitValues, string OriginStepId, string OutcomeFromExpression);
