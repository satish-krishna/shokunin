using System;
using System.Collections.Generic;
using System.Linq;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// Fail-fast: a step may declare AT MOST ONE shape marker among <see cref="StepDefinition.Foreach"/>/
/// <see cref="StepDefinition.If"/>/<see cref="StepDefinition.While"/>/<see cref="StepDefinition.Branches"/>/
/// <see cref="StepDefinition.Delay"/>/<see cref="StepDefinition.Schedule"/>/<see cref="StepDefinition.Recur"/>.
/// Before this check existed, a step declaring two or more of these (e.g. <c>delay</c> AND
/// <c>recur</c>, or <c>if</c> AND <c>foreach</c>) was NOT rejected:
/// <c>SwitchyardDefinitionLoader</c> dispatches a step to a shape via
/// <c>_strategies.First(s =&gt; s.Handles(step))</c>, where each strategy's own <c>Handles</c> checks
/// only its OWN marker (e.g. <c>ForeachStrategy.Handles</c> is <c>step.Foreach is not null</c>) --
/// so a step with two markers silently took whichever strategy happens to sit first in
/// <c>SwitchyardDefinitionLoader</c>'s declared order (foreach/if/while/parallel/delay/recur/schedule)
/// and had its OTHER marker(s) simply ignored, never validated, never built. That silent
/// first-wins precedence is exactly the "declare it and have it silently ignored" failure mode this
/// codebase's other load-time validations (see <see cref="ContainerBodyRouting"/>,
/// <see cref="StepValidation"/>) all refuse to allow.
/// </summary>
/// <remarks>
/// Runs BEFORE <see cref="SwitchyardDefinitionLoader.Load"/> ever calls
/// <c>StrategyFor</c>/<c>_strategies.First(Handles)</c> (i.e. before the flat id list is even built) --
/// the ambiguous first-wins pick happens at that very first call, so this check must run ahead of it,
/// not merely ahead of each strategy's own <c>ValidateDefinition</c>/<c>Build</c>. Walks the WHOLE
/// parsed step tree (top-level steps, plus every container's <c>do</c>/<c>branches</c> body steps,
/// recursively) rather than top-level steps only, since a body step is exactly as vulnerable to the
/// same silent first-wins dispatch as a top-level one -- <c>StrategyFor</c> is called uniformly for
/// every flattened step, body or not.
/// </remarks>
internal static class ShapeMarkerValidation
{
    public static void Validate(SwitchyardDefinition parsed, string workflowId)
    {
        foreach (var step in AllSteps(parsed.Steps))
        {
            var markers = new List<string>(capacity: 7);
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

            if (markers.Count > 1)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{step.Id}' declares multiple shape markers " +
                    $"({string.Join(", ", markers)}) -- a step may declare at most one of " +
                    "foreach/if/while/branches/delay/schedule/recur; the loader would otherwise " +
                    "silently pick the first one and drop the rest.");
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
