using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The other half of Task 7's arming: a hand-built, two-step definition that parks on
/// <see cref="EscalationTimerWorkflow.FiredEventName"/> keyed by one entity id, and on resume hands
/// the landed payload to <see cref="EscalationDispatchStep"/>. This is where the generic
/// <c>delay-&gt;publishEvent</c> mechanism's output becomes a
/// <see cref="IStatechartDispatcher.Dispatch"/> call -- <see cref="EnterStateStep"/> starts ONE of
/// these alongside every <see cref="EscalationTimerWorkflow"/> instance it arms.
/// </summary>
/// <remarks>
/// Ordering is a hygiene choice, not a correctness requirement: <c>EventWaitStep</c>'s subscription
/// uses <see cref="DateTime.MinValue"/> as its effective date (see its own remarks), so a publish
/// that lands before this bridge's wait step ever runs still matches -- the same
/// publish-before-subscribe guarantee ADR-0014's race tests already prove. <see cref="EnterStateStep"/>
/// nonetheless starts the bridge before the timer, mirroring the proven ordering in
/// <c>HostReentrancyOnPostgresTests</c>.
/// </remarks>
public static class EscalationBridgeWorkflow
{
    /// <summary>The workflow definition id every host registers this under and <see cref="EnterStateStep"/> starts by.</summary>
    public const string Id = "statechart-escalation-bridge";

    /// <summary>
    /// Builds the two-step definition. <see cref="WorkflowDefinition.DataType"/> is
    /// <see cref="JsonObject"/> -- <c>EventWaitStep</c> hard-casts <c>ctx.Workflow.Data</c> to
    /// <see cref="JsonObject"/> (ADR-0003), and <see cref="EscalationDispatchStep"/> reads the same
    /// document at <c>entityId</c>/<c>landed</c>.
    /// </summary>
    public static WorkflowDefinition Build()
    {
        var definition = new WorkflowDefinition
        {
            Id = Id,
            Version = 1,
            DataType = typeof(JsonObject),
        };

        var wait = new WorkflowStep<EventWaitStep>
        {
            Id = 0,
            Name = "Wait",
            ExternalId = "Wait",
            // Task 10: hand-built steps must set an explicit ErrorBehavior or fall into workflow-core's
            // default of uncapped Retry (ADR-0009's trap) -- mirrors every loader-built shape's own
            // Terminate choice (e.g. WaitForStrategy). EventWaitStep only ever throws on a Data-shape
            // bug (ADR-0003's JObject contract violated), never a transient condition worth retrying.
            ErrorBehavior = WorkflowErrorHandling.Terminate,
            Outcomes = new List<IStepOutcome>
            {
                new ValueOutcome
                {
                    Value = (Expression<Func<object, object>>)(_ => null!),
                    NextStep = 1,
                    ExternalNextStepId = "Dispatch",
                },
            },
        };
        wait.Inputs.Add(new MemberMapParameter(
            (Expression<Func<object, string>>)(_ => EscalationTimerWorkflow.FiredEventName),
            (Expression<Func<EventWaitStep, string>>)(s => s.EventName)));
        wait.Inputs.Add(new MemberMapParameter(
            (Expression<Func<object, string>>)(data => EscalationTimerWorkflow.ReadCorrelationKey(data)),
            (Expression<Func<EventWaitStep, string>>)(s => s.EventKey)));
        wait.Inputs.Add(new MemberMapParameter(
            (Expression<Func<object, string>>)(_ => "$.landed"),
            (Expression<Func<EventWaitStep, string?>>)(s => s.OutputPath)));

        var dispatch = new WorkflowStep<EscalationDispatchStep>
        {
            Id = 1,
            Name = "Dispatch",
            ExternalId = "Dispatch",
            // Task 10: same reasoning as `wait` above -- Terminate, not workflow-core's uncapped
            // default Retry. A failure here (a malformed landed payload, or Dispatch/ApplyTransitionStep
            // itself throwing downstream) should end this timer-fired instance cleanly; it must never
            // spin forever re-calling IStatechartDispatcher.Dispatch.
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        };

        definition.Steps.Add(wait);
        definition.Steps.Add(dispatch);
        return definition;
    }
}
