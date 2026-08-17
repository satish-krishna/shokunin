using System;
using System.Collections.Generic;
using System.Linq;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// Fail-fast: a container (foreach/if/while/recur/schedule) body step's routing must stay INSIDE its own
/// container. Two directions, both undefined runtime behavior if left unvalidated (a pointer
/// escaping/entering the container's child scope, since a body step lives in <c>Children</c>/the
/// Do-list convention, not the flat top-level routing graph):
/// <list type="bullet">
/// <item><description>
/// <b>Body -&gt; outside.</b> A body step's <see cref="StepDefinition.Next"/>, if set, must name
/// another step in the SAME <c>do</c> list. A body step's terminal step legitimately has no
/// <c>next</c> at all (it just ends the iteration) -- that is valid and not checked here. The same
/// applies to a body step's <see cref="OnErrorDefinition.CompensateWith"/> (via
/// <see cref="StepDefinition.OnError"/>) -- a fourth routing vector, structurally identical to
/// <c>next</c> for this purpose.
/// </description></item>
/// <item><description>
/// <b>Outside -&gt; body.</b> No NON-body routing target -- any top-level step's
/// <see cref="StepDefinition.Next"/>, any <see cref="StepDefinition.Outcomes"/> value, any
/// <see cref="StepDefinition.Default"/>, or any <see cref="OnErrorDefinition.CompensateWith"/> --
/// may resolve to a body step id, for ANY container in the workflow (not just the one the pointing
/// step happens to be near).
/// </description></item>
/// </list>
/// Runs once, over the whole <paramref name="parsed"/> step tree, before any
/// <see cref="WorkflowCore.Models.WorkflowStep"/> is built -- it needs the full picture (every
/// container's <c>do</c> list AND every top-level step's routing) up front, which no single
/// per-container validation (like the shape strategies' own pre-pass) has access to on its own.
/// Nested containers are already rejected elsewhere (the shape strategies' own validation), so a
/// body step's own <c>do</c> is never populated and this only ever walks one level deep.
/// </summary>
internal static class ContainerBodyRouting
{
    public static void Validate(SwitchyardDefinition parsed, string workflowId)
    {
        // id -> the set of sibling ids (including itself) in its own container's `do` list.
        var siblingsByBodyId = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        // id -> the owning container's kind word ("foreach"/"if"/"while"), for message text.
        var kindByBodyId = new Dictionary<string, string>(StringComparer.Ordinal);
        // Every id that is a body step of ANY container in this workflow.
        var allBodyIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var top in parsed.Steps)
        {
            if ((top.Foreach is null && top.If is null && top.While is null && top.Recur is null && top.Schedule is null) || top.Do is not { Count: > 0 })
            {
                continue;
            }

            var topKind = top.Foreach is not null ? "foreach" : top.If is not null ? "if" : top.While is not null ? "while" : top.Recur is not null ? "recur" : "schedule";
            var siblingIds = new HashSet<string>(top.Do.Select(b => b.Id), StringComparer.Ordinal);
            foreach (var bodyId in siblingIds)
            {
                allBodyIds.Add(bodyId);
                siblingsByBodyId[bodyId] = siblingIds;
                kindByBodyId[bodyId] = topKind;
            }
        }

        foreach (var top in parsed.Steps)
        {
            if (top.Branches is not { Count: > 0 })
            {
                continue;
            }

            foreach (var branch in top.Branches)
            {
                var branchIds = new HashSet<string>(branch.Select(b => b.Id), StringComparer.Ordinal);
                foreach (var branchStepId in branchIds)
                {
                    allBodyIds.Add(branchStepId);
                    siblingsByBodyId[branchStepId] = branchIds;   // siblings = ONLY this branch
                    kindByBodyId[branchStepId] = "parallel";
                }
            }
        }

        if (allBodyIds.Count == 0)
        {
            // No container in this workflow at all -- nothing to validate.
            return;
        }

        // (a) Body -> outside: each body step's `next`, if set, must stay within its own `do` list.
        foreach (var top in parsed.Steps)
        {
            if ((top.Foreach is null && top.If is null && top.While is null && top.Recur is null && top.Schedule is null) || top.Do is not { Count: > 0 })
            {
                continue;
            }

            var kind = top.Foreach is not null ? "foreach" : top.If is not null ? "if" : top.While is not null ? "while" : top.Recur is not null ? "recur" : "schedule";

            foreach (var bodyDef in top.Do)
            {
                if (string.IsNullOrEmpty(bodyDef.Next))
                {
                    // No `next` on a body step is valid -- it just ends the iteration.
                    continue;
                }

                if (!siblingsByBodyId[bodyDef.Id].Contains(bodyDef.Next))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': {kind} body step '{bodyDef.Id}' declares next " +
                        $"'{bodyDef.Next}', which is not another step within the same 'do' list " +
                        $"({kind} '{top.Id}') -- a body step may only route to a sibling body " +
                        "step; routing out of the body is not supported.");
                }
            }

            // Same direction, fourth routing vector: a body step's onError.compensateWith, if set,
            // must also stay within its own `do` list.
            foreach (var bodyDef in top.Do)
            {
                var compensateWith = bodyDef.OnError?.CompensateWith;
                if (string.IsNullOrEmpty(compensateWith))
                {
                    continue;
                }

                if (!siblingsByBodyId[bodyDef.Id].Contains(compensateWith))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': {kind} body step '{bodyDef.Id}' declares " +
                        $"onError.compensateWith '{compensateWith}', which is not another step within " +
                        $"the same 'do' list ({kind} '{top.Id}') -- a body step may only route to " +
                        "a sibling body step; routing out of the body is not supported.");
                }
            }
        }

        // (a, continued) Body -> outside, parallel branches: each branch step's next/
        // onError.compensateWith, if set, must stay within its own branch. BRANCH-phrased
        // messages (not the "do list"/"body step" wording -- that stays exclusive to the
        // foreach/if/while/recur/schedule container kinds).
        foreach (var top in parsed.Steps)
        {
            if (top.Branches is not { Count: > 0 })
            {
                continue;
            }

            foreach (var branch in top.Branches)
            {
                foreach (var branchStep in branch)
                {
                    foreach (var target in new[] { branchStep.Next, branchStep.OnError?.CompensateWith })
                    {
                        if (string.IsNullOrEmpty(target))
                        {
                            continue;
                        }

                        if (!siblingsByBodyId[branchStep.Id].Contains(target))
                        {
                            throw new InvalidOperationException(
                                $"Workflow '{workflowId}': parallel branch step '{branchStep.Id}' declares next/" +
                                $"compensateWith '{target}', which is not another step within the same branch " +
                                $"(parallel '{top.Id}') -- a branch step may only route to a sibling within its " +
                                "branch; routing out of the branch is not supported.");
                        }
                    }
                }
            }
        }

        // (b) Outside -> body: no top-level step's next/outcomes/default may resolve to a body id,
        // for ANY container in the workflow.
        foreach (var top in parsed.Steps)
        {
            if (!string.IsNullOrEmpty(top.Next) && allBodyIds.Contains(top.Next))
            {
                throw new InvalidOperationException(
                    IntoBodyMessage(workflowId, top.Id, "next", top.Next, kindByBodyId[top.Next]));
            }

            if (top.Outcomes is { Count: > 0 })
            {
                foreach (var (matchValue, targetStepId) in top.Outcomes)
                {
                    if (allBodyIds.Contains(targetStepId))
                    {
                        throw new InvalidOperationException(
                            IntoBodyMessage(
                                workflowId, top.Id, $"outcome '{matchValue}' ->", targetStepId,
                                kindByBodyId[targetStepId]));
                    }
                }
            }

            if (!string.IsNullOrEmpty(top.Default) && allBodyIds.Contains(top.Default))
            {
                throw new InvalidOperationException(
                    IntoBodyMessage(workflowId, top.Id, "default", top.Default, kindByBodyId[top.Default]));
            }

            var topCompensateWith = top.OnError?.CompensateWith;
            if (!string.IsNullOrEmpty(topCompensateWith) && allBodyIds.Contains(topCompensateWith))
            {
                throw new InvalidOperationException(
                    IntoBodyMessage(
                        workflowId, top.Id, "onError.compensateWith", topCompensateWith,
                        kindByBodyId[topCompensateWith]));
            }
        }
    }

    // Kind-aware "outside -> body" message: parallel branch steps get branch-phrased wording;
    // every other container kind's body steps get kind-neutral "body step" wording -- accurate for
    // both genuine loops (foreach/while/recur) and non-loop containers (if/schedule) alike. The
    // non-parallel clause uses "the {kind} body"/"the {kind} body step" rather than "a {kind}
    // body"/"a {kind} body step" -- "a" reads fine for foreach/while/recur/schedule but is
    // ungrammatical for kind == "if" ("a if body step"); "the" is grammatical for every kind,
    // including "if", with no article-selection logic needed.
    private static string IntoBodyMessage(string workflowId, string pointingStepId, string vector, string targetId, string kind) =>
        kind == "parallel"
            ? $"Workflow '{workflowId}': step '{pointingStepId}' declares {vector} '{targetId}', which is a " +
              "parallel branch step -- routing into a parallel branch from outside it is not supported."
            : $"Workflow '{workflowId}': step '{pointingStepId}' declares {vector} '{targetId}', which is the " +
              $"{kind} body step -- routing into the {kind} body from outside it is not supported.";
}
