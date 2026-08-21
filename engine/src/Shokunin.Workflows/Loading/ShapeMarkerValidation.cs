using System;
using System.Collections.Generic;
using System.Linq;

namespace Shokunin.Workflows.Loading;

/// <summary>
/// Fail-fast: a step may declare AT MOST ONE shape marker among <see cref="StepDefinition.Foreach"/>/
/// <see cref="StepDefinition.If"/>/<see cref="StepDefinition.While"/>/<see cref="StepDefinition.Branches"/>/
/// <see cref="StepDefinition.Delay"/>/<see cref="StepDefinition.Schedule"/>/<see cref="StepDefinition.Recur"/>/
/// <see cref="StepDefinition.WaitFor"/>/<see cref="StepDefinition.PublishEvent"/>.
/// Before this check existed, a step declaring two or more of these (e.g. <c>delay</c> AND
/// <c>recur</c>, or <c>if</c> AND <c>foreach</c>) was NOT rejected:
/// <c>ShokuninDefinitionLoader</c> dispatches a step to a shape via
/// <c>_strategies.First(s =&gt; s.Handles(step))</c>, where each strategy's own <c>Handles</c> checks
/// only its OWN marker (e.g. <c>ForeachStrategy.Handles</c> is <c>step.Foreach is not null</c>) --
/// so a step with two markers silently took whichever strategy happens to sit first in
/// <c>ShokuninDefinitionLoader</c>'s declared order (foreach/if/while/parallel/delay/recur/schedule/
/// waitFor) and had its OTHER marker(s) simply ignored, never validated, never built. That silent
/// first-wins precedence is exactly the "declare it and have it silently ignored" failure mode this
/// codebase's other load-time validations (see <see cref="ContainerBodyRouting"/>,
/// <see cref="StepValidation"/>) all refuse to allow.
/// </summary>
/// <remarks>
/// Runs BEFORE <see cref="ShokuninDefinitionLoader.Load"/> ever calls
/// <c>StrategyFor</c>/<c>_strategies.First(Handles)</c> (i.e. before the flat id list is even built) --
/// the ambiguous first-wins pick happens at that very first call, so this check must run ahead of it,
/// not merely ahead of each strategy's own <c>ValidateDefinition</c>/<c>Build</c>.
/// <para>
/// Walks the WHOLE parsed step tree (top-level steps, plus every container's <c>do</c>/<c>branches</c>
/// body steps, recursively) -- NOT because <c>StrategyFor</c> is ever called on a body step (it isn't:
/// <see cref="ShokuninDefinitionLoader.Load"/>'s build loop, <c>foreach (var step in parsed.Steps)
/// StrategyFor(step).Build(step, ctx)</c>, iterates only TOP-LEVEL <c>parsed.Steps</c>; every strategy
/// builds its OWN body/branch steps directly via <see cref="SchemaStepBuilder.BuildStep"/>, bypassing
/// strategy dispatch entirely). The real reason to recurse: a BODY step can just as easily declare
/// two-or-more markers, and the existing per-strategy body/branch checks that reject a single
/// disallowed marker are inconsistent and incomplete, not a safety net this check can rely on --
/// <see cref="Shapes.ForeachStrategy"/>'s body check looks only at <c>Foreach</c>;
/// <see cref="Shapes.IfStrategy"/>/<see cref="Shapes.WhileStrategy"/> look at
/// <c>Foreach</c>/<c>If</c>/<c>While</c>; <see cref="Shapes.RecurStrategy"/> adds <c>Recur</c>;
/// <see cref="Shapes.ScheduleStrategy"/> adds <c>Schedule</c>; and NONE of them look at <c>Delay</c> on
/// a body step (nor at <c>Branches</c>, other than <see cref="Shapes.ParallelStrategy"/>'s own
/// nested-container check on ITS OWN branch steps). Recursing this check into every container's
/// body/branch list closes that gap uniformly: it rejects a body/branch step declaring MORE THAN ONE
/// marker exactly as reliably as a top-level step, regardless of what the owning strategy's own
/// narrower check would or would not have caught. It does NOT fix the separate, narrower gap of a
/// body step declaring exactly one marker its owning strategy's own check happens to miss (e.g. a bare
/// <c>delay</c> inside a <c>foreach</c> body) -- that is a different validation gap, out of scope here.
/// </para>
/// </remarks>
internal static class ShapeMarkerValidation
{
    public static void Validate(ShokuninDefinition parsed, string workflowId)
    {
        foreach (var step in AllSteps(parsed.Steps))
        {
            var markers = new List<string>(capacity: 8);
            if (step.Foreach is not null)
            {
                markers.Add("foreach");
            }

            if (step.If is not null)
            {
                markers.Add("if");
            }

            if (step.While is not null)
            {
                markers.Add("while");
            }

            if (step.Branches is not null)
            {
                markers.Add("branches");
            }

            if (step.Delay is not null)
            {
                markers.Add("delay");
            }

            if (step.Schedule is not null)
            {
                markers.Add("schedule");
            }

            if (step.Recur is not null)
            {
                markers.Add("recur");
            }

            if (step.WaitFor is not null)
            {
                markers.Add("waitFor");
            }

            if (step.PublishEvent is not null)
            {
                markers.Add("publishEvent");
            }

            if (markers.Count > 1)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{step.Id}' declares multiple shape markers " +
                    $"({string.Join(", ", markers)}) -- a step may declare at most one of " +
                    "foreach/if/while/branches/delay/schedule/recur/waitFor/publishEvent; the loader would " +
                    "otherwise silently pick the first one and drop the rest.");
            }
        }
    }

    // Depth is not an issue in practice (nested containers are already rejected elsewhere, by each
    // shape strategy's own body-leaf-only validation), but this walks recursively rather than one
    // level deep on purpose: it must catch a conflict on a body/branch step exactly as reliably as on
    // a top-level one, with no assumption baked in about how deep a malformed tree could go.
    private static IEnumerable<StepDefinition> AllSteps(IEnumerable<StepDefinition> steps)
    {
        foreach (var step in steps)
        {
            yield return step;

            if (step.Do is { Count: > 0 })
            {
                foreach (var descendant in AllSteps(step.Do))
                {
                    yield return descendant;
                }
            }

            if (step.Branches is { Count: > 0 })
            {
                foreach (var descendant in AllSteps(step.Branches.SelectMany(branch => branch)))
                {
                    yield return descendant;
                }
            }
        }
    }
}
