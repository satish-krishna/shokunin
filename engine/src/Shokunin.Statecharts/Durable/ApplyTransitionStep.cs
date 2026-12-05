using System;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Diagnostics;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Json;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The durable half of one transition (ADR-0014 split-step, ADR-0015): load the entity through a DI
/// scope, resolve the guarded transition, and perform exactly ONE <c>seq</c>-fenced write plus its
/// audit-log append. This is Task 1's single-write logic (<see cref="StatechartRuntime.Drain"/>'s
/// per-transition body) reused verbatim -- same load order, same merge, same status-before-write
/// computation, same one <c>Save</c> -- just resolved against durable step input instead of an
/// in-process queue, and with its own DI-scoped <see cref="IEntityStore"/> instead of a captured
/// singleton (<see cref="EfEntityStore"/> is registered Scoped; a captured singleton would throw
/// under <c>ValidateScopes</c>).
/// </summary>
/// <remarks>
/// The <c>seq</c> fence on the single <c>Save</c> call is the ONLY concurrency backstop here. This
/// step deliberately does NOT re-check <see cref="StateEventInput.PostWriteSeq"/> against anything --
/// the epoch gate that decides whether a transition should even be attempted lives in Task 6's
/// dispatcher (single home for that check, per the plan). If the entity moved between the
/// dispatcher's gate check and this write, the fenced <c>Save</c> throws
/// <see cref="ConcurrencyException"/> and this step fails -- workflow-core's own retry/error policy
/// governs what happens next (Task 10), not this step.
/// </remarks>
public sealed class ApplyTransitionStep : StepBodyAsync
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly StatechartCatalog _catalog;
    private readonly Func<DateTimeOffset> _clock;
    private readonly IWorkflowHost _host;
    private readonly ILogger<ApplyTransitionStep> _logger;

    public ApplyTransitionStep(
        IServiceScopeFactory scopeFactory, StatechartCatalog catalog, Func<DateTimeOffset> clock,
        IWorkflowHost host, ILogger<ApplyTransitionStep> logger)
    {
        _scopeFactory = scopeFactory;
        _catalog = catalog;
        _clock = clock;
        _host = host;
        _logger = logger;
    }

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        // Yield before any synchronous IEntityStore I/O: WorkflowCore's QueueConsumer.Execute calls
        // ExecuteItem directly (not Task.Run), so when GetWorkflowInstance completes synchronously
        // on loopback I/O, this step enters on the single dequeue-loop thread and would otherwise
        // block all subsequent workflow dequeues until this step yields (issue #50).
        await Task.Yield();

        var input = StateEventInput.From(ctx);

        // Resolve IEntityStore through a fresh scope, never a captured singleton -- EfEntityStore
        // (and its StatechartDbContext) are registered Scoped; a step field captured once at DI
        // construction time would be a singleton-captures-scoped bug that ValidateScopes catches.
        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();

        var entity = store.Load(input.EntityId)
            ?? throw new InvalidOperationException($"Entity '{input.EntityId}' not found.");

        // The entity's own pin decides which statechart governs this transition (ADR-0031), so one
        // host can carry entities on many definitions -- and an entity pinned to version N keeps
        // transitioning by version N even after a later version is published under the same id.
        var compiled = await _catalog.Get(entity, ctx.CancellationToken).ConfigureAwait(false);
        var def = compiled.Definition;
        var state = def.States[entity.State];

        var merged = entity.Data.DeepClone().AsObject();
        if (input.Payload is not null)
            JsonNodeMerge.MergeReplaceArrays(merged, input.Payload);

        // Load a live child rollup only when a transition guard for this event actually inspects
        // `children.*` (or on child.changed events), so statecharts that do not use hierarchies pay
        // zero extra query cost.
        ChildSummary? children = null;
        if (TransitionResolver.RequiresChildSummary(state, input.Type)
            || input.Type == ChildConventions.ChangedEvent)
        {
            var entityQuery = scope.ServiceProvider.GetService<IEntityQuery>();
            if (entityQuery is not null)
            {
                children = await entityQuery.SummarizeChildren(entity.Id, ctx.CancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // Both calls take `merged` RAW (unwrapped) -- Resolve wraps it internally as {"data": merged}
        // for guard evaluation (ADR-0017); do not wrap it here too. Mirrors StatechartRuntime.Drain.
        var transition = compiled.Resolver.Resolve(state, input.Type, merged, children);
        if (transition is null)
        {
            if (input.Type == ActivityConventions.FailedEvent)
            {
                // Activity died with no domain transition for it: mark the entity Failed (detection +
                // terminal mark) rather than leave it silently stuck. Seq-fenced write + log, same
                // pattern as the happy path below; the entity stays in the state it failed in.
                var failFrom = entity.State;
                var failSeq = entity.Seq;
                entity.Status = EntityStatus.Failed;
                entity.ClosedAt = _clock();
                store.SaveWithLog(entity, new TransitionRecord(
                    PseudoKey.New(), input.EntityId, failSeq, failFrom, input.Type, null, failFrom, input.By,
                    _clock()));
                _logger.LogWarning(
                    "Activity failed for entity {EntityId} in state {State}; marked Failed (seq {Seq}->{New}).",
                    input.EntityId, failFrom, failSeq, failSeq + 1);

                // Nothing new was ENTERED (the entity stays in the state it failed in) -- complete
                // with a null postWriteSeq so EnterStateStep no-ops instead of re-launching the
                // failed state's activity on a now-Failed entity (which would be an infinite failure
                // loop once a real launcher is wired). Any escalation timer still armed for this
                // state no-ops later on the dispatcher's epoch gate, so this is fully safe.
                return input.Complete(ctx, DispatchOutcome.Failed, postWriteSeq: null);
            }

            if ((input.Type == ActivityConventions.SettledEvent || (state.Terminal && input.FromActivity))
                && entity.Status == EntityStatus.InProgress)
            {
                // An activity completed without an event (or a terminal state's activity finished
                // with an event that has no explicit transition): validate and merge any payload
                // into entity data, and settle the entity in its current state (Completed + ClosedAt
                // for terminal states, WaitingOnHuman for non-terminal states).
                compiled.Validator.Validate(merged);

                var settleState = entity.State;
                var settlePreSeq = entity.Seq;
                var settledStatus = state.Terminal ? EntityStatus.Completed : EntityStatus.WaitingOnHuman;
                var settleSpan = Activity.Current;
                StatechartDiagnostics.StampTransitionAttempt(
                    settleSpan, settleState, settleState, settledStatus.ToString(), guard: null);

                entity.Data = merged;
                entity.Status = settledStatus;
                if (state.Terminal) entity.ClosedAt = _clock();

                // Seq-fenced Save (advances Seq by 1 without writing a synthetic transition record).
                // Advancing Seq stops ActivitySweep and epoch-gates any duplicate completion delivery.
                store.Save(entity);
                var settlePostSeq = settlePreSeq + 1;

                StatechartDiagnostics.StampCommitted(settleSpan, settlePreSeq);
                _logger.LogInformation(
                    "Activity settled for entity {EntityId} in state {State} (seq {Seq}->{NewSeq}, status {Status}).",
                    input.EntityId, settleState, settlePreSeq, settlePostSeq, settledStatus);

                // If a non-terminal state declares BOTH an activity and a deadline, advancing Seq
                // invalidates the timer armed on entry (armedSeq == settlePreSeq). Cancel that pair
                // and re-arm for the remaining time keyed on settlePostSeq so the deadline still
                // fires accurately once the entity rests in WaitingOnHuman.
                if (!state.Terminal && state.Deadline is not null)
                {
                    var oldKey = EscalationTimerWorkflow.CorrelationKey(input.EntityId, settlePreSeq);
                    await EscalationCancellation.CancelArmedPair(_host, oldKey).ConfigureAwait(false);

                    var enteredAt = EscalationArming.ResolveEnteredAt(entity, store);
                    var duration = EscalationTimerWorkflow.ParseAfterString(state.Deadline.After);
                    var remaining = duration - (_clock() - enteredAt);
                    await EscalationArming.ArmPair(
                        _host,
                        input.EntityId,
                        settleState,
                        settlePostSeq,
                        EscalationArming.FormatRemaining(remaining),
                        state.Deadline.Emit,
                        _logger).ConfigureAwait(false);
                }

                // Null postWriteSeq so EnterStateStep does NOT re-launch this state's activity.
                return input.Complete(ctx, DispatchOutcome.Transitioned, postWriteSeq: null);
            }

            if (entity.Status == EntityStatus.InProgress && !input.FromActivity && !input.IsArmed)
            {
                // External command arrived while an activity is in flight and has no transition from
                // the current state: signal Deferred so command intake holds it as pending and
                // replays it once the entity settles or transitions.
                StatechartDiagnostics.StampDeferred(Activity.Current, entity.State);
                _logger.LogInformation(
                    "Event {EventType} deferred while entity {EntityId} is InProgress in state {State}.",
                    input.Type, input.EntityId, entity.State);
                return input.Complete(ctx, DispatchOutcome.Deferred, postWriteSeq: null);
            }

            // Unhandled event: no-op, no write -- mirrors StatechartRuntime.Drain's `continue`.
            // Complete with a null postWriteSeq so EnterStateStep also no-ops (nothing was entered).
            // Mark the ambient dispatch span so this silent drop ("the button did nothing") is
            // queryable.
            StatechartDiagnostics.StampUnhandled(Activity.Current, entity.State);
            _logger.LogInformation(
                "Event {EventType} is unhandled in state {State} for entity {EntityId}; dropped (no transition).",
                input.Type, entity.State, input.EntityId);
            return input.Complete(ctx, DispatchOutcome.DroppedUnhandled, postWriteSeq: null);
        }

        compiled.Validator.Validate(merged);   // reject a malformed write before it persists

        var from = entity.State;
        var target = def.States[transition.To];
        var status = target.Activity is not null ? EntityStatus.InProgress
                   : target.Terminal ? EntityStatus.Completed
                   : EntityStatus.WaitingOnHuman;

        // Stamp the transition ATTEMPT onto the ambient dispatch span (the dispatcher starts one span
        // per inbound event, and this step runs synchronously under it via RunWorkflowSync, so
        // Activity.Current is that span -- proven to flow across the sync-runner boundary by
        // ActivityContextFlowProbeTests). The transitioned VERDICT is stamped AFTER the write below,
        // never here, so a span cannot claim a transition that SaveWithLog then rejects.
        var span = Activity.Current;
        StatechartDiagnostics.StampTransitionAttempt(span, from, transition.To, status.ToString(), transition.When);

        entity.Data = merged;
        entity.State = transition.To;
        entity.Status = status;
        if (status == EntityStatus.Completed) entity.ClosedAt = _clock();

        // The record captures entity.Seq BEFORE SaveWithLog runs -- SaveWithLog is non-mutating on
        // the passed entity (same contract as Save), so entity.Seq here is still the pre-advance seq
        // the write is fenced at, exactly like StatechartRuntime.Drain. This is ALSO exactly the
        // armedSeq EnterStateStep stamped when the entity entered `from` (Task 8, ADR-0022 (d)) --
        // seq only ever advances by exactly one per transition, so the pre-write seq we captured
        // when ENTERING `from` is the same value the entity still holds right before LEAVING it now.
        var preWriteSeq = entity.Seq;
        var record = new TransitionRecord(
            PseudoKey.New(), input.EntityId, preWriteSeq, from, input.Type, transition.When, transition.To,
            input.By, _clock());

        // ONE atomic commit: the seq-fenced entity write AND its transition-log append together --
        // a crash between them (the original two-call Save()+AppendLog() defect) is now structurally
        // impossible (Task 8, ADR-0015/ADR-0018).
        store.SaveWithLog(entity, record);

        // The NEW seq (post-advance) for EnterStateStep's hand-off -- the store advances to Seq+1
        // on a successful SaveWithLog (IEntityStore.SaveWithLog's documented contract, same as Save's).
        var postWriteSeq = entity.Seq + 1;

        // The verdict, stamped only now that SaveWithLog has committed (issue #1: never before it).
        StatechartDiagnostics.StampCommitted(span, preWriteSeq);
        _logger.LogInformation(
            "Transition {From} --{EventType}--> {To} committed for entity {EntityId} (seq {Seq}->{NewSeq}, status {Status}).",
            from, input.Type, transition.To, input.EntityId, preWriteSeq, postWriteSeq, status);

        // Task 8 (ADR-0022 (d)): the state we just LEFT (`state`, resolved above BEFORE entity.State
        // was mutated to transition.To) may still have an armed escalation timer/bridge racing this
        // very decision -- now that the decision has won and committed, cancel that pair so it does
        // not sit parked for its (possibly hours-long) delay. Guarded ONLY on "the leaving state
        // declared a deadline" -- NOT on transition.To != from: a self-loop re-enters the SAME state
        // definition, but EnterStateStep is about to arm a BRAND NEW pair keyed on the NEW post-write
        // seq (a distinct correlationKey from this one), so cancelling the OLD arming here can never
        // race or collide with the pair about to be created.
        //
        // Review fix (IMPORTANT #2): EXCEPT when input.Type IS the leaving state's own deadline emit
        // -- the "timer wins" path. There, EscalationDispatchStep calls IStatechartDispatcher.Dispatch
        // synchronously from inside the bridge's own currently-executing step, while workflow-core's
        // non-reentrant per-instance lock is still held for that SAME bridge instance id. Cancelling
        // here would target the very instance that is running this call stack: TerminateWorkflow can
        // never win that lock, so the bounded retry loop burns all its attempts (~500ms) EVERY
        // escalation timeout while holding the per-entity lock the whole time. There is also nothing
        // useful to cancel in that case -- the timer already fired and the bridge is in the middle of
        // completing itself.
        if (state.Deadline is not null && input.Type != state.Deadline.Emit)
        {
            var leavingCorrelationKey = EscalationTimerWorkflow.CorrelationKey(input.EntityId, preWriteSeq);
            await EscalationCancellation.CancelArmedPair(_host, leavingCorrelationKey).ConfigureAwait(false);
        }

        // Completed LAST, after the cancellation above, deliberately: a throw from CancelArmedPair
        // terminates this step (ErrorBehavior=Terminate), and the dispatcher's Terminated check
        // already reports DispatchOutcome.Error for that instance regardless of what the data says.
        // Ordering the write-back after the cancel therefore changes nothing observable, and keeps
        // the step's single exit the call that performs it.
        return input.Complete(ctx, DispatchOutcome.Transitioned, postWriteSeq);
    }
}
