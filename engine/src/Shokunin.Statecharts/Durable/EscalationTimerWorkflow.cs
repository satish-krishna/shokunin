using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Newtonsoft.Json.Linq;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Primitives;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// Task 7's one net-new capability (ADR-0019): a hand-built (no loader -- mirrors
/// <see cref="TransitionWorkflow"/>'s "no loader, no DSL" reasoning), two-step, GENERIC
/// <c>delay(after) -&gt; publishEvent(...)</c> workflow, composed ENTIRELY from workflow-core's own
/// <see cref="Delay"/> primitive and Task 3's <see cref="PublishEventStep"/>. Neither step, nor this
/// class, reads an entity or a <c>seq</c> -- it knows only what its own seeded <see cref="JObject"/>
/// Data carries (<c>after</c>, <c>entityId</c>, <c>timeoutPayload</c>), CLAUDE.md's
/// domain-agnostic-engine rule held even for this statechart-specific arming call site.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="EnterStateStep"/> arms one instance of this workflow per deadline entry, seeding
/// <c>timeoutPayload</c> with the entry epoch (<c>StateEventInput.PostWriteSeq</c>) stamped as
/// <c>armedSeq</c> -- the value a later, real transition will have moved past by the time a stale
/// timer fires, which is exactly what makes the dispatcher's epoch gate (Task 6) able to drop it.
/// </para>
/// <para>
/// On fire, step 1 publishes <see cref="FiredEventName"/> (a CONSTANT, not the target statechart
/// event name -- the target event name travels INSIDE the payload instead) keyed by the armed
/// entity id. <see cref="EscalationBridgeWorkflow"/> -- entity-aware, and armed by
/// <see cref="EnterStateStep"/> alongside this timer -- is the only subscriber; it turns that publish
/// into one <see cref="IStatechartDispatcher.Dispatch"/> call. This split (a generic timer here,
/// an entity-aware bridge next to it) is what keeps every line in THIS file ignorant of what an
/// "entity" even is.
/// </para>
/// </remarks>
public static class EscalationTimerWorkflow
{
    /// <summary>The workflow definition id every host registers this under and <see cref="EnterStateStep"/> starts by.</summary>
    public const string Id = "statechart-escalation-timer";

    /// <summary>
    /// The constant workflow-core event name every armed timer publishes on fire, keyed by the
    /// entity id. The TARGET statechart event (e.g. <c>"deploy.timed-out"</c>) is carried inside the
    /// published payload's <c>type</c> field, not as this event's own name -- one constant name lets
    /// one generic <see cref="EscalationBridgeWorkflow"/> shape serve every deadline-bearing state.
    /// </summary>
    public const string FiredEventName = "statechart.escalation.fired";

    /// <summary>
    /// Builds the two-step definition. <see cref="WorkflowDefinition.DataType"/> is
    /// <see cref="JObject"/> -- required, not incidental: both <see cref="Delay"/>'s Input mapping
    /// below and <see cref="PublishEventStep.RunAsync"/> itself hard-cast <c>ctx.Workflow.Data</c> to
    /// <see cref="JObject"/> (ADR-0003).
    /// </summary>
    public static WorkflowDefinition Build()
    {
        var definition = new WorkflowDefinition
        {
            Id = Id,
            Version = 1,
            DataType = typeof(JObject),
        };

        var wait = new WorkflowStep<Delay>
        {
            Id = 0,
            Name = "Wait",
            ExternalId = "Wait",
            // A bad/unparseable 'after' must end the INSTANCE Terminated, never workflow-core's own
            // default of uncapped Retry (ADR-0009's trap) -- same reasoning DelayStrategy applies to
            // every loader-built delay leaf.
            ErrorBehavior = WorkflowErrorHandling.Terminate,
            Outcomes = new List<IStepOutcome>
            {
                new ValueOutcome
                {
                    // ExecutionResult.Next() sets OutcomeValue = null; the match-value lambda must
                    // also return null (ignoring the data) to route unconditionally to Fire.
                    Value = (Expression<Func<object, object>>)(_ => null!),
                    NextStep = 1,
                    ExternalNextStepId = "Fire",
                },
            },
        };
        wait.Inputs.Add(new MemberMapParameter(
            (Expression<Func<object, TimeSpan>>)(data => ParseAfter(data)),
            (Expression<Func<Delay, TimeSpan>>)(s => s.Period)));

        var fire = new WorkflowStep<PublishEventStep>
        {
            Id = 1,
            Name = "Fire",
            ExternalId = "Fire",
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        };
        fire.Inputs.Add(new MemberMapParameter(
            (Expression<Func<object, string>>)(_ => FiredEventName),
            (Expression<Func<PublishEventStep, string>>)(s => s.EventName)));
        fire.Inputs.Add(new MemberMapParameter(
            (Expression<Func<object, string>>)(data => ReadCorrelationKey(data)),
            (Expression<Func<PublishEventStep, string>>)(s => s.EventKey)));
        fire.Inputs.Add(new MemberMapParameter(
            (Expression<Func<object, string>>)(_ => "$.timeoutPayload"),
            (Expression<Func<PublishEventStep, string?>>)(s => s.PayloadPath)));

        definition.Steps.Add(wait);
        definition.Steps.Add(fire);
        return definition;
    }

    /// <summary>
    /// The workflow-core event KEY both this timer's publish and <see cref="EscalationBridgeWorkflow"/>'s
    /// wait correlate on: the entity id AND the arming's entry epoch (<c>armedSeq</c>). Keying on the
    /// entity alone lets one timer's fire wake every parked bridge for that entity (a published event
    /// reaches every subscription matching name+key), which completes -- and so silently loses -- the
    /// deadlines of the entity's other live deadline states. The epoch narrows each timer to its own bridge.
    /// </summary>
    public static string CorrelationKey(string entityId, long armedSeq) => $"{entityId}:{armedSeq}";

    /// <summary>
    /// Reads the pre-computed <c>correlationKey</c> (see <see cref="CorrelationKey"/>) out of the
    /// seeded <see cref="JObject"/> Data -- <see cref="EnterStateStep"/> stamps the same value onto
    /// both the timer and its bridge so their publish/wait keys match.
    /// </summary>
    internal static string ReadCorrelationKey(object data) =>
        ((JObject)data)["correlationKey"]?.Value<string>()
            ?? throw new InvalidOperationException("Escalation timer: 'correlationKey' is required.");

    /// <summary>
    /// Coerces the seeded <c>after</c> field (a TimeSpan literal or an ISO-8601 duration, e.g.
    /// <c>"PT2H"</c> -- ADR-0012) to a <see cref="TimeSpan"/>, throwing (=&gt; Terminate, per
    /// <see cref="WorkflowErrorHandling.Terminate"/> above) for anything unparseable. A local copy of
    /// <c>Shokunin.Workflows.Loading.IntervalBinding</c>'s two-format parse -- that type is
    /// <c>internal</c> to <c>Shokunin.Workflows</c>, unreachable from this hand-built definition.
    /// </summary>
    internal static TimeSpan ParseAfter(object data)
    {
        var raw = ((JObject)data)["after"]?.Value<string>()
            ?? throw new InvalidOperationException("Escalation timer: 'after' is required.");

        if (TimeSpan.TryParse(raw, out var span))
        {
            return span;
        }

        try
        {
            return System.Xml.XmlConvert.ToTimeSpan(raw);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException(
                $"Escalation timer: 'after' value '{raw}' is not a parseable TimeSpan or ISO-8601 duration.");
        }
    }
}
