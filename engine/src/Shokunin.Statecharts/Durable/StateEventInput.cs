using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The typed input to one <see cref="TransitionWorkflow"/> instance (ADR-0015): the one event to
/// apply to one entity. A plain POCO, serialized to a <see cref="JsonObject"/> at the dispatch
/// boundary (<see cref="Seed"/>) and deserialized back out inside each step body
/// (<see cref="From(IStepExecutionContext)"/>), so the persisted shape stays a
/// <see cref="JsonObject"/> while the step bodies hold a typed value.
/// </summary>
/// <remarks>
/// <para>
/// This type is NOT the workflow's <c>DataType</c> and is never persisted itself -- see
/// <see cref="TransitionWorkflow.Build"/> for why the persisted shape must be a
/// <see cref="JsonObject"/> (ADR-0003) and not this class. The <c>camelCase</c> member names below
/// ARE the persisted contract: in-flight instance data outlives a deployment, so renaming one is a
/// data migration, not a refactor.
/// </para>
/// <para>
/// <b>The detached-copy hand-off, and the guard that makes it safe.</b>
/// <see cref="From(IStepExecutionContext)"/> hands each step body its OWN copy of the data, not a
/// view onto the live instance <see cref="JsonObject"/>. Neither <see cref="PostWriteSeq"/> nor
/// <see cref="Outcome"/> has an accessible setter: <see cref="Complete"/> is the only thing in the
/// process that can set them, and it always writes the whole POCO back onto
/// <c>ctx.Workflow.Data</c> before returning <see cref="ExecutionResult"/>.
/// </para>
/// </remarks>
public sealed class StateEventInput
{
    private const string EntityIdMember = "entityId";
    private const string TypeMember = "type";

    /// <summary>
    /// Isolated serializer options for both directions: global <c>camelCase</c> naming, explicit
    /// <c>null</c> emission (<see cref="JsonIgnoreCondition.Never"/>) so unset
    /// <see cref="PostWriteSeq"/> and <see cref="Outcome"/> are always written as JSON <c>null</c>,
    /// and a tolerant string-only <see cref="DispatchOutcome"/> converter that degrades unrecognized
    /// values to <see langword="null"/> rather than throwing out of a dispatch read.
    /// </summary>
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new TolerantDispatchOutcomeConverter() },
    };

    /// <summary>
    /// The seeding path: builds the workflow data for one inbound event, ready to hand to
    /// <c>StartWorkflow</c>/<c>RunWorkflowSync</c>.
    /// </summary>
    public static JsonObject Seed(
        string entityId,
        string type,
        JsonObject? payload = null,
        string? by = null,
        bool fromActivity = false,
        bool isArmed = false) =>
        new StateEventInput
        {
            EntityId = entityId,
            Type = type,
            Payload = payload?.DeepClone().AsObject(),
            By = by,
            FromActivity = fromActivity,
            IsArmed = isArmed,
        }.ToData();

    /// <summary>The step-body read path: deserializes the running instance's data into a typed copy.</summary>
    /// <exception cref="InvalidOperationException">The instance data is not a <see cref="JsonObject"/>.</exception>
    public static StateEventInput From(IStepExecutionContext ctx)
    {
        if (ctx.Workflow.Data is not JsonObject data)
            throw new InvalidOperationException(
                $"Transition workflow instance data must be a {nameof(JsonObject)} (ADR-0003), but was " +
                $"'{ctx.Workflow.Data?.GetType().FullName ?? "null"}'.");

        return From(data);
    }

    /// <summary>Deserializes instance data into a typed copy, naming any required member it is missing.</summary>
    public static StateEventInput From(JsonObject data)
    {
        var input = data.Deserialize<StateEventInput>(SerializerOptions)
            ?? throw new InvalidOperationException("Transition workflow instance data deserialized to null.");

        Require(input.EntityId, EntityIdMember);
        Require(input.Type, TypeMember);
        return input;
    }

    /// <summary>Serializes this input to the <see cref="JsonObject"/> form workflow-core persists.</summary>
    public JsonObject ToData() => JsonSerializer.SerializeToNode(this, SerializerOptions)!.AsObject();

    /// <summary>The entity this transition applies to.</summary>
    public string EntityId { get; init; } = null!;

    /// <summary>The statechart event type (e.g. <c>"prd.approved"</c>).</summary>
    public string Type { get; init; } = null!;

    /// <summary>Optional data merged into the entity's <c>Data</c> before the guarded transition resolves.</summary>
    public JsonObject? Payload { get; init; }

    /// <summary>Optional actor/principal that raised the event (logged on the <c>TransitionRecord</c>).</summary>
    public string? By { get; init; }

    /// <summary>True when this event was routed back from a completed activity workflow.</summary>
    public bool FromActivity { get; init; }

    /// <summary>True when this event carried an epoch-gate <see cref="Runtime.StateEvent.ArmedSeq"/>.</summary>
    public bool IsArmed { get; init; }

    /// <summary>
    /// Written by <see cref="ApplyTransitionStep"/> through <see cref="Complete"/>, read by
    /// <see cref="EnterStateStep"/>: the entity's new <c>Seq</c> after the single fenced write.
    /// <c>null</c> when no transition matched; <c>0</c> stays distinct from <c>null</c>.
    /// </summary>
    [JsonInclude]
    public long? PostWriteSeq { get; private set; }

    /// <summary>
    /// Written by <see cref="ApplyTransitionStep"/> through <see cref="Complete"/> and read back
    /// by <see cref="StatechartDispatcher"/> off the completed instance's data. Persisted as its
    /// <c>camelCase</c> enum name (never its numeric ordinal) via
    /// <see cref="TolerantDispatchOutcomeConverter"/>, which degrades unrecognized values to
    /// <see langword="null"/> rather than throwing.
    /// </summary>
    [JsonInclude]
    public DispatchOutcome? Outcome { get; private set; }

    /// <summary>
    /// Records this step's verdict and writes the full POCO back onto <c>ctx.Workflow.Data</c>
    /// before returning <see cref="ExecutionResult.Next"/>.
    /// </summary>
    public ExecutionResult Complete(IStepExecutionContext ctx, DispatchOutcome outcome, long? postWriteSeq)
    {
        PostWriteSeq = postWriteSeq;
        Outcome = outcome;
        ctx.Workflow.Data = ToData();
        return ExecutionResult.Next();
    }

    private static void Require(string? value, string member)
    {
        if (string.IsNullOrEmpty(value))
            throw new InvalidOperationException(
                $"Transition workflow instance data is missing required member '{member}'.");
    }

    private sealed class TolerantDispatchOutcomeConverter : JsonConverter<DispatchOutcome?>
    {
        public override DispatchOutcome? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                var raw = reader.GetString();
                return Enum.TryParse<DispatchOutcome>(raw, ignoreCase: true, out var parsed)
                    ? parsed
                    : null;
            }

            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                reader.Skip();
            }

            return null;
        }

        public override void Write(Utf8JsonWriter writer, DispatchOutcome? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteStringValue(JsonNamingPolicy.CamelCase.ConvertName(value.Value.ToString()));
        }
    }
}
