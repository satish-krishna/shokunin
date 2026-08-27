using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The typed input to one <see cref="TransitionWorkflow"/> instance (ADR-0015): the one event to
/// apply to one entity. A plain POCO, serialized to a <see cref="JObject"/> at the dispatch boundary
/// (<see cref="Seed"/>) and deserialized back out inside each step body (<see cref="From(IStepExecutionContext)"/>),
/// so the persisted shape stays a <see cref="JObject"/> while the step bodies hold a typed value.
/// </summary>
/// <remarks>
/// <para>
/// This type is NOT the workflow's <c>DataType</c> and is never persisted itself -- see
/// <see cref="TransitionWorkflow.Build"/> for why the persisted shape must be a <see cref="JObject"/>
/// (ADR-0003) and not this class. The member names below ARE the persisted contract: in-flight
/// instance data outlives a deployment, so renaming one is a data migration, not a refactor.
/// </para>
/// <para>
/// <b>The detached-copy hand-off, and the guard that makes it safe.</b>
/// <see cref="From(IStepExecutionContext)"/> hands each step body its OWN copy of the data, not a
/// view onto the live instance <see cref="JObject"/>. Two members ride that data as hand-offs:
/// <see cref="PostWriteSeq"/> (written by <see cref="ApplyTransitionStep"/>, read by
/// <see cref="EnterStateStep"/> across a persistence boundary -- ADR-0014's split-step) and
/// <see cref="Outcome"/> (written by <see cref="ApplyTransitionStep"/>, read by
/// <see cref="StatechartDispatcher"/> off the COMPLETED instance's data). On a detached copy, a
/// write to either is lost unless it also lands back on <c>ctx.Workflow.Data</c>.
/// </para>
/// <para>
/// That omission is not left to discipline: neither member has an accessible setter.
/// <see cref="Complete"/> is the only thing in the process that can set them, and it always writes
/// the whole POCO back onto <c>ctx.Workflow.Data</c> before handing the step its
/// <see cref="ExecutionResult"/>. "Set the verdict but forget to save" is therefore not
/// representable -- the step cannot even reach a verdict except through the call that saves it.
/// Delete the write-back inside <see cref="Complete"/> and
/// <c>StateEventInputTests.Complete_writes_the_verdict_back_onto_the_instance_data</c> fails,
/// together with the durable transition, crash-recovery, and dispatcher-outcome suites.
/// </para>
/// <para>
/// <see cref="PostWriteSeq"/> is serialized as a JSON null (rather than omitted) when it is unset,
/// so that "nothing was entered" stays distinguishable from a real seq of <c>0</c> on every
/// provider: a missing member and a JSON null both read back as <c>null</c>, while a stored <c>0</c>
/// reads back as <c>0</c>.
/// </para>
/// </remarks>
public sealed class StateEventInput
{
    private const string EntityIdMember = "entityId";
    private const string TypeMember = "type";

    /// <summary>
    /// The one serializer both directions go through. Built with <see cref="JsonSerializer.Create(JsonSerializerSettings)"/>,
    /// NOT <c>CreateDefault</c>: the latter folds in ambient <see cref="JsonConvert.DefaultSettings"/>,
    /// which a host is free to set, and the persisted member names must not depend on that.
    /// <see cref="NullValueHandling.Include"/> is what writes an unset <see cref="PostWriteSeq"/> as a
    /// JSON null instead of omitting the member.
    /// </summary>
    private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings
    {
        NullValueHandling = NullValueHandling.Include,
        MissingMemberHandling = MissingMemberHandling.Ignore,
    });

    /// <summary>
    /// The seeding path: builds the workflow data for one inbound event, ready to hand to
    /// <c>StartWorkflow</c>/<c>RunWorkflowSync</c>.
    /// </summary>
    /// <remarks>
    /// Returns the <see cref="JObject"/> itself rather than a <see cref="StateEventInput"/> instance,
    /// deliberately: workflow data must be a <see cref="JObject"/> (ADR-0003), and the Mongo adapter
    /// enforces it -- its amended <c>WorkflowInstance.Data</c> Bson member serializer rejects anything
    /// else. A POCO handed to <c>StartWorkflow</c> works silently on the EF/Postgres adapter and fails
    /// EVERY dispatch on Mongo, which is exactly the defect this shape exists to make unrepresentable.
    /// Because <c>StartWorkflow</c>'s data parameter is typed <c>object</c>, a caller handed a typed
    /// instance could pass it straight through and still compile; handing back the <see cref="JObject"/>
    /// means the only thing a caller CAN pass is the serialized form.
    /// </remarks>
    public static JObject Seed(string entityId, string type, JObject? payload = null, string? by = null) =>
        new StateEventInput
        {
            EntityId = entityId,
            Type = type,
            Payload = payload,
            By = by,
        }.ToData();

    /// <summary>The step-body read path: deserializes the running instance's data into a typed copy.</summary>
    /// <exception cref="InvalidOperationException">The instance data is not a <see cref="JObject"/>.</exception>
    public static StateEventInput From(IStepExecutionContext ctx)
    {
        if (ctx.Workflow.Data is not JObject data)
            throw new InvalidOperationException(
                $"Transition workflow instance data must be a {nameof(JObject)} (ADR-0003), but was " +
                $"'{ctx.Workflow.Data?.GetType().FullName ?? "null"}'.");

        return From(data);
    }

    /// <summary>Deserializes instance data into a typed copy, naming any required member it is missing.</summary>
    /// <exception cref="InvalidOperationException">
    /// A required member (<c>entityId</c>, <c>type</c>) is absent or JSON null. Named here, at the read,
    /// rather than surfacing as a <see cref="NullReferenceException"/> at an arbitrary later use site.
    /// </exception>
    public static StateEventInput From(JObject data)
    {
        var input = data.ToObject<StateEventInput>(Serializer)
            ?? throw new InvalidOperationException("Transition workflow instance data deserialized to null.");

        Require(input.EntityId, EntityIdMember);
        Require(input.Type, TypeMember);
        return input;
    }

    /// <summary>Serializes this input to the <see cref="JObject"/> form workflow-core persists.</summary>
    public JObject ToData() => JObject.FromObject(this, Serializer);

    /// <summary>The entity this transition applies to.</summary>
    [JsonProperty(EntityIdMember)]
    public string EntityId { get; init; } = null!;

    /// <summary>The statechart event type (e.g. <c>"prd.approved"</c>).</summary>
    [JsonProperty(TypeMember)]
    public string Type { get; init; } = null!;

    /// <summary>Optional data merged into the entity's <c>Data</c> before the guarded transition resolves.</summary>
    [JsonProperty("payload")]
    public JObject? Payload { get; init; }

    /// <summary>Optional actor/principal that raised the event (logged on the <c>TransitionRecord</c>).</summary>
    [JsonProperty("by")]
    public string? By { get; init; }

    /// <summary>
    /// Written by <see cref="ApplyTransitionStep"/> through <see cref="Complete"/>, read by
    /// <see cref="EnterStateStep"/>: the entity's new <c>Seq</c> after the single fenced write -- the
    /// POST-WRITE seq, i.e. the entry epoch <see cref="EnterStateStep"/> stamps onto an armed
    /// escalation timer's payload. <c>null</c> when <c>TransitionResolver.Resolve</c> found no
    /// matching transition (unhandled event, no write) -- <see cref="EnterStateStep"/> treats a null
    /// <see cref="PostWriteSeq"/> as "nothing to enter" and no-ops. A real seq of <c>0</c> is stored
    /// as the number <c>0</c> and stays distinct from that null.
    /// </summary>
    /// <remarks>
    /// Named <c>PostWriteSeq</c>, NOT <c>ArmedSeq</c>, to avoid colliding in name (not meaning) with
    /// <see cref="Shokunin.Statecharts.Runtime.StateEvent.ArmedSeq"/> -- that field is the INBOUND
    /// epoch-gate check on a timeout event (the dispatcher), the opposite direction of this
    /// apply-&gt;enter hand-off. There is no accessible setter on purpose; see this type's remarks.
    /// </remarks>
    [JsonProperty("postWriteSeq")]
    public long? PostWriteSeq { get; private set; }

    /// <summary>
    /// The raw persisted form of <see cref="Outcome"/>: the enum's NAME, never its ordinal. An ordinal
    /// makes reordering <see cref="DispatchOutcome"/> a silent misreading of every in-flight instance,
    /// and workflow data outlives a deployment. Kept as a string rather than letting a converter bind
    /// the enum directly so that an unrecognized name degrades to <c>null</c> -- and thence to
    /// <see cref="DispatchOutcome.Error"/> at the dispatcher's fallback -- instead of throwing out of a
    /// dispatch call and turning a soft degrade into a failed command.
    /// </summary>
    [JsonProperty("outcome")]
    private string? OutcomeName { get; set; }

    /// <summary>
    /// Written by <see cref="ApplyTransitionStep"/> through <see cref="Complete"/> at each of its
    /// exits and read back by <see cref="StatechartDispatcher"/> off the returned instance's data --
    /// the same hand-off channel <see cref="PostWriteSeq"/> rides. Null until a step completes, which
    /// is how the dispatcher tells "the step never ran" from any verdict the step reached.
    /// </summary>
    [JsonIgnore]
    public DispatchOutcome? Outcome =>
        Enum.TryParse<DispatchOutcome>(OutcomeName, out var parsed) ? parsed : null;

    /// <summary>
    /// Records this step's verdict and hands back the step's <see cref="ExecutionResult"/> -- the ONLY
    /// way <see cref="PostWriteSeq"/> and <see cref="Outcome"/> can be set, and it always writes the
    /// result back onto <c>ctx.Workflow.Data</c> so the hand-off survives the detached copy
    /// <see cref="From(IStepExecutionContext)"/> handed out. See this type's remarks for why the
    /// write-back lives here rather than at each call site.
    /// </summary>
    /// <param name="ctx">The executing step's context, whose <c>Workflow.Data</c> is replaced.</param>
    /// <param name="outcome">The verdict this step reached.</param>
    /// <param name="postWriteSeq">
    /// The entity's seq after the fenced write, or <c>null</c> when nothing was entered.
    /// </param>
    public ExecutionResult Complete(IStepExecutionContext ctx, DispatchOutcome outcome, long? postWriteSeq)
    {
        PostWriteSeq = postWriteSeq;
        OutcomeName = outcome.ToString();
        ctx.Workflow.Data = ToData();
        return ExecutionResult.Next();
    }

    private static void Require(string? value, string member)
    {
        if (string.IsNullOrEmpty(value))
            throw new InvalidOperationException(
                $"Transition workflow instance data is missing required member '{member}'.");
    }
}
