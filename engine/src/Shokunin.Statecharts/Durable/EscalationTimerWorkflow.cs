using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Text.Json.Nodes;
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
/// class, reads an entity or a <c>seq</c> -- it knows only what its own seeded
/// <see cref="JsonObject"/> Data carries (<c>after</c>, <c>correlationKey</c>, <c>timeoutPayload</c>).
/// </summary>
public static class EscalationTimerWorkflow
{
    /// <summary>The workflow definition id every host registers this under and <see cref="EnterStateStep"/> starts by.</summary>
    public const string Id = "statechart-escalation-timer";

    /// <summary>
    /// The constant workflow-core event name every armed timer publishes on fire, keyed by the
    /// correlation key. The TARGET statechart event (e.g. <c>"deploy.timed-out"</c>) is carried
    /// inside the published payload's <c>type</c> field.
    /// </summary>
    public const string FiredEventName = "statechart.escalation.fired";

    public static WorkflowDefinition Build()
    {
        var definition = new WorkflowDefinition
        {
            Id = Id,
            Version = 1,
            DataType = typeof(JsonObject),
        };

        var wait = new WorkflowStep<Delay>
        {
            Id = 0,
            Name = "Wait",
            ExternalId = "Wait",
            ErrorBehavior = WorkflowErrorHandling.Terminate,
            Outcomes = new List<IStepOutcome>
            {
                new ValueOutcome
                {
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

    public static string CorrelationKey(string entityId, long armedSeq) => $"{entityId}:{armedSeq}";

    internal static string ReadCorrelationKey(object data) =>
        ((JsonObject)data)["correlationKey"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Escalation timer: 'correlationKey' is required.");

    internal static TimeSpan ParseAfter(object data)
    {
        var raw = ((JsonObject)data)["after"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Escalation timer: 'after' is required.");

        return ParseAfterString(raw);
    }

    internal static TimeSpan ParseAfterString(string raw)
    {
        if (TimeSpan.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var span))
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
