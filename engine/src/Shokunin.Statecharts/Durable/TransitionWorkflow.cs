using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Newtonsoft.Json.Linq;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The durable transition workflow (ADR-0015's headline design): a short, hand-built
/// (no loader, no DSL -- CLAUDE.md's one hard rule) two-step <see cref="WorkflowDefinition"/> that
/// applies ONE transition and dies. <see cref="ApplyTransitionStep"/> (Id 0) does the single
/// <c>seq</c>-fenced write; <see cref="EnterStateStep"/> (Id 1) is the side-effecting pointer. Built
/// the same way as <c>ProgrammaticBranchingTests.BuildDefinition</c>/
/// <c>HostReentrancyOnPostgresTests.BuildParentDefinition</c>: a plain unconditional
/// <see cref="ValueOutcome"/> whose match-value lambda returns <c>null</c> (matching
/// <see cref="ExecutionResult.Next"/>'s <c>OutcomeValue == null</c>) routes step 0 to step 1.
/// </summary>
/// <remarks>
/// <para>
/// Both step bodies have constructor dependencies (<c>IServiceScopeFactory</c>,
/// <c>StatechartDefinition</c>, etc.), so -- per the footgun Task 4 surfaced -- every host that runs
/// this hand-built definition MUST register <see cref="ApplyTransitionStep"/> and
/// <see cref="EnterStateStep"/> explicitly (e.g. <c>services.AddTransient&lt;ApplyTransitionStep&gt;()</c>).
/// A hand-built <see cref="WorkflowDefinition"/> gets none of the loader's load-time
/// <c>ValidateStepConstructible</c> protection -- an unregistered DI-dependent step type here
/// silently stalls the workflow instance forever instead of throwing.
/// </para>
/// <para>
/// <b>ErrorBehavior (Task 10, a Task 7 review carry-forward).</b> Neither step set
/// <see cref="WorkflowStep.ErrorBehavior"/> before Task 10 -- leaving both on workflow-core's own
/// DEFAULT, which is uncapped <see cref="WorkflowErrorHandling.Retry"/> (the ADR-0009 trap every
/// loader-built shape deliberately forces to <see cref="WorkflowErrorHandling.Terminate"/> to avoid).
/// Both steps here now do the same: <c>apply.ErrorBehavior = Terminate</c> and
/// <c>enter.ErrorBehavior = Terminate</c>.
/// </para>
/// <para>
/// For <see cref="ApplyTransitionStep"/> specifically, a bounded, re-resolving retry
/// (reload the entity against its NEW state and re-attempt <c>Resolve</c>) was considered for its
/// <see cref="Runtime.ConcurrencyException"/> case -- a genuine concurrent event racing this one may
/// legitimately apply next. It was rejected for v1: workflow-core's native
/// <see cref="WorkflowStep.ErrorBehavior"/> is a per-STEP setting, not per-exception-type, so a native
/// <c>Retry</c> here would retry EVERY exception this step can throw, including
/// <see cref="Runtime.DataValidationException"/> and genuine bugs -- exactly the outcomes the task
/// brief calls out as "should Terminate, not retry." Building a bounded, exception-discriminating
/// retry loop INSIDE the step body was also rejected: it adds real branching complexity to the one
/// path that performs the single <c>seq</c>-fenced write, for a race window Plan 3's fenced lock
/// closes properly (serializing writers instead of racing them). <c>Terminate</c> is the safe,
/// uniform choice for v1: the losing transition ends cleanly, the winner's write already landed, and
/// the entity is never left torn -- see <c>ConcurrentEventsSerializeTests</c> for the proof. The
/// dropped event is not silently lost in practice either -- callers dispatch through
/// <see cref="IStatechartDispatcher"/>, and a caller/retry-policy above the workflow layer can
/// re-dispatch the same event; that re-dispatch starts a FRESH <see cref="TransitionWorkflow"/>
/// instance that loads the entity's now-current state, which is exactly the "reload and re-resolve"
/// behavior a bounded in-step retry would have done, just one layer up and not bounded by this step's
/// own error handling.
/// </para>
/// </remarks>
public static class TransitionWorkflow
{
    /// <summary>The workflow definition id every host registers this under and every caller starts by.</summary>
    public const string Id = "statechart-transition";

    /// <summary>Builds the two-step definition. Callers register it via <c>IWorkflowRegistry.RegisterWorkflow</c>.</summary>
    public static WorkflowDefinition Build()
    {
        var definition = new WorkflowDefinition
        {
            Id = Id,
            Version = 1,
            // The instance data is a JObject, never a POCO. ADR-0003's convention is that workflow
            // data is always a JObject, and the Mongo adapter enforces it: its
            // ScopedWorkflowDataSerialization amends WorkflowInstance.Data's Bson member serializer to
            // one that throws NotSupportedException for any value that is not a JObject. A POCO here
            // therefore works silently on the EF/Postgres adapter -- which stores Data as a JSON blob
            // that Json.NET round-trips natively -- and fails EVERY dispatch on Mongo, inside
            // MongoPersistenceProvider.CreateNewWorkflow. StateEventInput is a typed POCO serialized
            // INTO this JObject at the dispatch boundary and deserialized back out in each step body
            // (issue #30); it is never itself the persisted shape.
            DataType = typeof(JObject),
        };

        var apply = new WorkflowStep<ApplyTransitionStep>
        {
            Id = 0,
            Name = "ApplyTransition",
            ExternalId = "ApplyTransition",
            // Task 10: never fall into workflow-core's default of uncapped Retry (ADR-0009's trap).
            // See this class's remarks for why Terminate, not a bounded Retry, is the choice here.
            ErrorBehavior = WorkflowErrorHandling.Terminate,
            Outcomes = new List<IStepOutcome>
            {
                new ValueOutcome
                {
                    // ExecutionResult.Next() sets OutcomeValue = null; the match-value lambda must
                    // also return null (ignoring the data) to route unconditionally to EnterState.
                    Value = (Expression<Func<object, object>>)(_ => null!),
                    NextStep = 1,
                    ExternalNextStepId = "EnterState",
                },
            },
        };

        var enter = new WorkflowStep<EnterStateStep>
        {
            Id = 1,
            Name = "EnterState",
            ExternalId = "EnterState",
            // Task 10: mirrors `apply` above -- the write already landed by the time this step runs,
            // so a launch failure here should end the instance cleanly, never retry unbounded.
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        };

        definition.Steps.Add(apply);
        definition.Steps.Add(enter);
        return definition;
    }
}
