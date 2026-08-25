using System;
using Newtonsoft.Json.Linq;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// A typed view over the <see cref="TransitionWorkflow"/> instance's <c>Data</c> <see cref="JObject"/>
/// (ADR-0015): the one event to apply to one entity. Seeded by the caller (the dispatcher, or a test
/// calling <c>host.StartWorkflow</c> directly) with <see cref="EntityId"/>/<see cref="Type"/> and
/// optionally <see cref="Payload"/>/<see cref="By"/>; <see cref="PostWriteSeq"/> starts unset and is
/// written by <see cref="ApplyTransitionStep"/> for <see cref="EnterStateStep"/> to read -- the
/// hand-off between the two composed steps (ADR-0014 split-step).
/// </summary>
/// <remarks>
/// <para>
/// This type is NOT the workflow's <c>DataType</c> and is never persisted itself. It holds no state of
/// its own beyond the <see cref="Data"/> reference: every property reads and writes members of that
/// one <see cref="JObject"/>, so mutating a property through this view mutates the live instance data
/// workflow-core persists. Callers seed the data with <see cref="Seed"/>, which hands back the
/// <see cref="JObject"/> for <c>StartWorkflow</c>/<c>RunWorkflowSync</c>; step bodies wrap
/// <c>ctx.Workflow.Data</c> back up with <see cref="StateEventInput(JObject)"/>. See <see cref="TransitionWorkflow.Build"/> for why the
/// persisted shape must be a <see cref="JObject"/> and not this class.
/// </para>
/// <para>
/// <see cref="PostWriteSeq"/> is written as a JSON null (rather than by removing the member) when it is
/// unset, so that "nothing was entered" stays distinguishable from a real seq of <c>0</c> on every
/// provider: a missing member and a JSON null both read back as <c>null</c>, while a stored <c>0</c>
/// reads back as <c>0</c>.
/// </para>
/// </remarks>
public sealed class StateEventInput
{
    private const string EntityIdMember = "entityId";
    private const string TypeMember = "type";
    private const string PayloadMember = "payload";
    private const string ByMember = "by";
    private const string PostWriteSeqMember = "postWriteSeq";
    private const string OutcomeMember = "outcome";

    private readonly JObject _data;

    /// <summary>
    /// The seeding path: builds the workflow data for one inbound event, ready to hand to
    /// <c>StartWorkflow</c>/<c>RunWorkflowSync</c>.
    /// </summary>
    /// <remarks>
    /// Returns the <see cref="JObject"/> itself rather than a typed <see cref="StateEventInput"/>
    /// instance, deliberately: workflow data must be a <see cref="JObject"/> (ADR-0003), and the Mongo
    /// adapter enforces it -- its amended <c>WorkflowInstance.Data</c> Bson member serializer rejects
    /// anything else. A POCO handed to <c>StartWorkflow</c> works silently on the EF/Postgres adapter
    /// and fails EVERY dispatch on Mongo, which is exactly the defect this shape exists to make
    /// unrepresentable. Because <c>StartWorkflow</c>'s data parameter is typed <c>object</c>, a
    /// seeding constructor would let a caller pass the view itself and still compile; there is no such
    /// constructor, so the only thing a caller can seed is the <see cref="JObject"/>.
    /// </remarks>
    public static JObject Seed(string entityId, string type, JObject? payload = null, string? by = null)
    {
        var input = new StateEventInput(new JObject())
        {
            EntityId = entityId,
            Type = type,
            Payload = payload,
            By = by,
        };

        return input.Data;
    }

    /// <summary>Creates a view over an existing <see cref="JObject"/> -- the step-body read path.</summary>
    public StateEventInput(JObject data)
    {
        _data = data;
    }

    /// <summary>
    /// The underlying workflow data. This is the value handed to <c>StartWorkflow</c>/
    /// <c>RunWorkflowSync</c>, and the value <c>ctx.Workflow.Data</c> carries.
    /// </summary>
    public JObject Data => _data;

    /// <summary>The entity this transition applies to.</summary>
    public string EntityId
    {
        get => ReadString(EntityIdMember)!;
        set => _data[EntityIdMember] = value;
    }

    /// <summary>The statechart event type (e.g. <c>"prd.approved"</c>).</summary>
    public string Type
    {
        get => ReadString(TypeMember)!;
        set => _data[TypeMember] = value;
    }

    /// <summary>Optional data merged into the entity's <c>Data</c> before the guarded transition resolves.</summary>
    public JObject? Payload
    {
        get => _data[PayloadMember] as JObject;
        set => _data[PayloadMember] = value ?? (JToken)JValue.CreateNull();
    }

    /// <summary>Optional actor/principal that raised the event (logged on the <c>TransitionRecord</c>).</summary>
    public string? By
    {
        get => ReadString(ByMember);
        set => _data[ByMember] = value ?? (JToken)JValue.CreateNull();
    }

    /// <summary>
    /// Written by <see cref="ApplyTransitionStep"/>, read by <see cref="EnterStateStep"/>: the
    /// entity's new <c>Seq</c> after the single fenced write -- the POST-WRITE seq, i.e. the entry
    /// epoch <see cref="EnterStateStep"/> stamps onto an armed escalation timer's payload.
    /// Left <c>null</c> when <c>TransitionResolver.Resolve</c> found no matching transition
    /// (unhandled event, no write) -- <see cref="EnterStateStep"/> treats a null
    /// <see cref="PostWriteSeq"/> as "nothing to enter" and no-ops. A real seq of <c>0</c> is stored
    /// as the number <c>0</c> and stays distinct from that null.
    /// </summary>
    /// <remarks>
    /// Named <c>PostWriteSeq</c>, NOT <c>ArmedSeq</c>, to avoid colliding in name (not meaning) with
    /// <see cref="Shokunin.Statecharts.Runtime.StateEvent.ArmedSeq"/> -- that field is the INBOUND
    /// epoch-gate check on a timeout event (the dispatcher), the opposite direction of this
    /// apply-&gt;enter hand-off.
    /// </remarks>
    public long? PostWriteSeq
    {
        get
        {
            var token = _data[PostWriteSeqMember];
            return token is null || token.Type == JTokenType.Null ? null : token.Value<long>();
        }
        set => _data[PostWriteSeqMember] = value is null ? JValue.CreateNull() : new JValue(value.Value);
    }

    /// <summary>
    /// Written by <see cref="ApplyTransitionStep"/> at each of its exits and read back by
    /// <see cref="StatechartDispatcher"/> off the returned instance's data -- the same instance-JObject
    /// hand-off channel <see cref="PostWriteSeq"/> already rides. Null until the step sets it, which is
    /// how the dispatcher tells "the step never ran" from any verdict the step reached.
    /// </summary>
    /// <remarks>
    /// Stored as the enum's NAME, never its ordinal. An ordinal makes reordering the enum a silent
    /// misreading of every in-flight instance, and workflow data outlives a deployment.
    /// </remarks>
    public DispatchOutcome? Outcome
    {
        get
        {
            var token = _data[OutcomeMember];
            if (token is null || token.Type == JTokenType.Null) return null;
            return Enum.TryParse<DispatchOutcome>(token.Value<string>(), out var parsed) ? parsed : null;
        }
        set => _data[OutcomeMember] = value is null ? JValue.CreateNull() : new JValue(value.Value.ToString());
    }

    private string? ReadString(string member)
    {
        var token = _data[member];
        return token is null || token.Type == JTokenType.Null ? null : token.Value<string>();
    }
}
