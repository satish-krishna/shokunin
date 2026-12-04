using System.Threading.Tasks;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 2 of the activity-spine slice -- a small test-project <see cref="SchemaStep{TInput,TOutput}"/>
/// that emits a constant <c>{ event, payload }</c> outcome, mirroring exactly how every loader test
/// defines its own step types (<c>DecideBranchStep</c>, <c>MarkShipStep</c>): this is Slice A
/// scaffolding, not the "domain ships as pure data" bar Slice B owns.
/// </summary>
/// <remarks>
/// <para>
/// <b>Binding decision.</b> The brief's sketch (an <c>"input": { "event": "..." }</c> JSON key on a
/// step) is NOT something the loader supports: <see cref="Loading.StepDefinition"/> has no generic
/// literal-object field, and the plain (non-<c>waitFor</c>/<c>publishEvent</c>) leaf shape
/// (<see cref="Loading.Shapes.SchemaStepStrategy"/>) wires only <c>inputPath</c>/<c>outputPath</c>/
/// <c>onError</c>/<c>outcomes</c> onto a step -- there is no per-step literal-object Input mechanism to
/// reach for.
/// </para>
/// <para>
/// Instead this uses a capability the loader's <c>jmespath</c> binder ALREADY has: JMESPath's own
/// backtick JSON-literal syntax (e.g. <c>`{"event": "build.succeeded"}`</c>) evaluates to a fixed JSON
/// value, completely independent of the workflow's Data -- confirmed empirically against the exact
/// <c>JmesPath.Net</c> package this repo depends on (<c>DevLab.JmesPath</c> 1.0.304): parsing and
/// transforming that expression against arbitrary input data returns the literal JSON object every
/// time. So each activity JSON declares <c>"inputLanguage": "jmespath"</c> and an <c>inputPath</c> that
/// is a JMESPath literal carrying that activity's constant <c>{ event, payload }</c> shape --
/// <see cref="Execute"/> is then a pure pass-through of the bound <see cref="JsonObject"/>. This needed
/// ZERO changes to <see cref="Loading.ShokuninDefinitionLoader"/> or any shape strategy -- it is a
/// literal-binding trick riding entirely on the already-registered "jmespath" <c>IPathBinder</c>, not a
/// new loader capability.
/// </para>
/// <para>
/// <c>outputPath</c> is deliberately omitted (not <c>"$"</c>) on every activity JSON: the brief's own
/// sketch used <c>"$"</c>, but <c>Paths.LocationWriter</c>'s <c>BareRoot</c> diagnostic explicitly
/// rejects a bare <c>"$"</c> OutputPath ("Use a null/empty OutputPath instead of '$' to merge the
/// output at root") -- confirmed by reading <c>LocationWriter.ParseSimpleLocationPath</c> before
/// authoring the fixtures. Omitting <c>outputPath</c> merges <see cref="Execute"/>'s output at the
/// workflow's Data root, which is exactly what the sketch intended.
/// </para>
/// </remarks>
public sealed class EmitOutcomeStep : SchemaStep<JsonObject, JsonObject>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("EmitOutcomeStep", "Test step EmitOutcomeStep.", "Test");

    protected override Task<JsonObject> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult(input);
}
