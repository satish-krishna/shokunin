using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Json;
using Shokunin.Workflows.Paths;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Steps;

/// <summary>
/// A generic event-wait leaf: parks on a workflow-core external event, and on resume writes the
/// event payload into the workflow <see cref="JsonObject"/> at <see cref="OutputPath"/>, then
/// continues. Mirrors <c>WorkflowCore.Primitives.WaitFor</c> (park while the pointer's event is
/// unpublished, Next once published) plus the payload landing. Agent-agnostic: knows nothing of
/// kata. EffectiveDate is DateTime.MinValue so an event published BEFORE this step subscribes
/// still matches (the publish-before-subscribe race — see WaitForRaceTests).
/// </summary>
public sealed class EventWaitStep : StepBody
{
    public string EventName { get; set; } = default!;
    public string EventKey { get; set; } = default!;
    public string? OutputPath { get; set; }

    public override ExecutionResult Run(IStepExecutionContext ctx)
    {
        if (!ctx.ExecutionPointer.EventPublished)
        {
            return ExecutionResult.WaitForEvent(EventName, EventKey, DateTime.MinValue);
        }

        if (ctx.Workflow.Data is not JsonObject data)
        {
            throw new InvalidOperationException(
                "EventWaitStep requires ctx.Workflow.Data to be a JsonObject directly (ADR-0003).");
        }

        var payload = ctx.ExecutionPointer.EventData;
        JsonNode? token = payload switch
        {
            null => null,
            JsonNode node => node.Parent is not null ? node.DeepClone() : node,
            _ => JsonSerializer.SerializeToNode(payload, ShokuninJsonOptions.Default),
        };

        if (string.IsNullOrEmpty(OutputPath))
        {
            if (token is JsonObject obj)
            {
                JsonNodeMerge.MergeReplaceArrays(data, obj);
            }
            // A non-object payload with no OutputPath has nowhere to merge; require OutputPath for scalars.
        }
        else
        {
            LocationWriter.WriteAtPath(data, OutputPath, token);
        }

        return ExecutionResult.Next();
    }
}
