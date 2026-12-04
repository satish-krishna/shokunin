using System;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 5's failure-detection fixture activity (<c>fail-wf.json</c>): a leaf step whose body
/// unconditionally throws, registered with <c>"onError": { "behavior": "terminate" }</c> so the
/// instance ends <see cref="WorkflowCore.Models.WorkflowStatus.Terminated"/> instead of retrying
/// forever (ADR-0009). Mirrors <c>Shokunin.Workflows.Tests.ErrorHandlingTests.AlwaysThrowsStep</c>
/// (a different project, cannot be reused directly).
/// </summary>
public sealed class ThrowingStep : SchemaStep<JsonObject, JsonObject>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("ThrowingStep", "Test step ThrowingStep.", "Test");

    protected override Task<JsonObject> Execute(JsonObject input, IStepExecutionContext ctx) =>
        throw new InvalidOperationException("ThrowingStep always throws (fail-wf.json's activity).");
}
