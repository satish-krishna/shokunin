using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Diagnostics;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The side-effecting half of one transition (ADR-0014 split-step, ADR-0015): launches the target
/// state's activity, and (Task 7) arms the escalation timer if the target declares a deadline. This
/// is its OWN step, downstream of <see cref="ApplyTransitionStep"/>'s single write, specifically so
/// that recovery after a crash between the write and this step re-runs only the side effect, never
/// the write itself (the write's <c>seq</c> fence makes it safe to re-run standalone; the launch is
/// idempotency-sensitive in a different way -- Task 8's recovery proof, not this step's job).
/// </summary>
public sealed class EnterStateStep : StepBodyAsync
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly StatechartCatalog _catalog;
    private readonly IActivityLauncher _launcher;
    private readonly IWorkflowHost _host;
    private readonly ILogger<EnterStateStep> _logger;

    public EnterStateStep(
        IServiceScopeFactory scopeFactory, StatechartCatalog catalog, IActivityLauncher launcher, IWorkflowHost host,
        ILogger<EnterStateStep> logger)
    {
        _scopeFactory = scopeFactory;
        _catalog = catalog;
        _launcher = launcher;
        _host = host;
        _logger = logger;
    }

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        // A detached copy, not a view: this step only READS the hand-off, so it never needs a
        // write-back. ApplyTransitionStep's Complete already persisted PostWriteSeq onto the
        // instance data before the split-step's persistence boundary.
        var input = StateEventInput.From(ctx);

        // ApplyTransitionStep no-op'd (unhandled event, no write) -- nothing was entered.
        if (input.PostWriteSeq is null)
            return ExecutionResult.Next();

        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        var entity = store.Load(input.EntityId)
            ?? throw new InvalidOperationException($"Entity '{input.EntityId}' not found.");

        // Same resolution as ApplyTransitionStep: the entity's pin, not an injected definition.
        var def = (await _catalog.Get(entity, ctx.CancellationToken).ConfigureAwait(false)).Definition;
        var target = def.States[entity.State];

        // A terminal target never launches an activity, mirroring StatechartRuntime.Drain/Create.
        if (!target.Terminal && target.Activity is not null)
            await _launcher.Launch(target.Activity, entity).ConfigureAwait(false);

        // Task 7 (ADR-0019): a non-terminal target that declares a deadline arms an escalation
        // timer racing the decision. The timer (delay->publishEvent, generic, entity-agnostic) and
        // its bridge (waitFor->Dispatch, the ONLY entity-aware step in the composition) are two
        // SEPARATE workflow instances, started here together -- see EscalationTimerWorkflow's and
        // EscalationBridgeWorkflow's own remarks for why. The bridge is started first purely as a
        // hygiene ordering choice (EventWaitStep's DateTime.MinValue effective date makes either
        // order correct -- see EscalationBridgeWorkflow's remarks).
        if (!target.Terminal && target.Deadline is not null)
        {
            // input.PostWriteSeq (renamed from ArmedSeq, a Task 6 review finding -- it collided in
            // name, not meaning, with StateEvent.ArmedSeq's inbound epoch-gate field) is the ENTRY
            // epoch: the entity's seq immediately after this transition's write. A later real
            // transition advances seq past it, which is exactly what lets the dispatcher's epoch
            // gate (Task 6) drop this timer's fire as a no-op if it arrives late.
            var armedSeq = input.PostWriteSeq!.Value;

            // The timer's publish and the bridge's wait correlate on (entityId, armedSeq), NOT the
            // entity id alone: an entity can hold more than one live deadline bridge at once (it left
            // one deadline state via a decision -- nothing cancels that state's timer/bridge -- and
            // entered another). Keyed on the entity alone under one constant event name, a single
            // timer's fire would wake AND complete EVERY parked bridge for the entity, silently losing
            // the other states' still-valid deadlines. The entry epoch makes each timer wake only its
            // own bridge.
            var correlationKey = EscalationTimerWorkflow.CorrelationKey(input.EntityId, armedSeq);

            // A child span under the ambient dispatch span (this step runs inside the dispatch slice)
            // wrapping the two arming StartWorkflow I/O calls, so a slow/failed arm is visible in the
            // trace; the log makes the same event visible at the console (ADR: escalation arm).
            using var armSpan = StatechartDiagnostics.Source.StartActivity(StatechartDiagnostics.Spans.EscalationArm);
            armSpan?.SetTag(StatechartDiagnostics.Tags.EntityId, input.EntityId);
            armSpan?.SetTag(StatechartDiagnostics.Tags.State, entity.State);
            armSpan?.SetTag(StatechartDiagnostics.Tags.ArmedSeq, armedSeq);

            // Task 8 (ADR-0022 (d)): both instances are stamped with reference = correlationKey --
            // proven by TerminateByReferenceSpikeTests to round-trip onto WorkflowInstance.Reference
            // and be queryable back out through IPersistenceProvider -- so ApplyTransitionStep can
            // find and terminate this exact pair later if the entity leaves this state before the
            // deadline fires (EscalationCancellation.CancelArmedPair).
            try
            {
                await _host.StartWorkflow(EscalationBridgeWorkflow.Id, new JObject
                {
                    ["entityId"] = input.EntityId,
                    ["correlationKey"] = correlationKey,
                }, reference: correlationKey).ConfigureAwait(false);

                await _host.StartWorkflow(EscalationTimerWorkflow.Id, new JObject
                {
                    ["after"] = target.Deadline.After,
                    ["correlationKey"] = correlationKey,
                    ["timeoutPayload"] = new JObject
                    {
                        ["type"] = target.Deadline.Emit,
                        ["armedSeq"] = armedSeq,
                    },
                }, reference: correlationKey).ConfigureAwait(false);

                _logger.LogInformation(
                    "Armed escalation deadline {After} on state {State} for entity {EntityId} (armedSeq {ArmedSeq}, key {CorrelationKey}).",
                    target.Deadline.After, entity.State, input.EntityId, armedSeq, correlationKey);
            }
            catch (Exception ex)
            {
                // A failed arm propagates (the step is ErrorBehavior=Terminate, so it surfaces via the
                // dispatch span's error outcome too) -- mark the arm span itself so it does not dispose
                // looking like a successful arm, then rethrow.
                armSpan?.SetStatus(ActivityStatusCode.Error, ex.Message);
                throw;
            }
        }

        // The entry succeeded, so the transition is complete: clear ADR-0035's mark. Reached only
        // after the launch and any arming have both returned -- a throw from either propagates above
        // (the step is ErrorBehavior=Terminate) and leaves the mark set, which is exactly what an
        // operator needs to see.
        //
        // Conditional on the seq this step was handed, and deliberately non-seq-advancing. Clearing
        // through Save would advance seq a second time for one transition and gate out the escalation
        // timer armed a few lines above, which carries this very value as its armedSeq -- see
        // IEntityStore.ClearPendingEnter.
        store.ClearPendingEnter(input.EntityId, input.PostWriteSeq!.Value);

        return ExecutionResult.Next();
    }
}
