using System;
using System.Collections.Generic;
using System.Linq;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Switchyard.Workflows.ErrorHandling;

/// <summary>
/// Engine-enforced <c>maxRetries</c> cap (spec §4.2/ADR-0008) -- Task 8 Part 2, the gated seam. A
/// public, host-agnostic component: the library ships this MECHANISM only. It does not touch
/// <see cref="IWorkflowHost"/> and never wires itself onto one -- per ADR-0001 (library/service
/// split), attaching it (<c>host.OnStepError += enforcer.Handle;</c>, after resolving both from DI) is
/// the consuming host's call, not this library's.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why <see cref="Handle"/>'s signature matches <c>WorkflowCore.Interface.StepErrorEventHandler</c>
/// exactly.</b> Decompiling <c>WorkflowCore.Services.WorkflowExecutor.Execute</c> (WorkflowCore.dll
/// 3.14.0, ilspycmd) shows its catch block calls
/// <c>_executionResultProcessor.HandleStepException(workflow, def, pointer, step, ex)</c> (native
/// retry/suspend/terminate/compensate -- <c>ExecutionPointer.RetryCount</c> already incremented,
/// <c>SleepUntil</c> already primed for another attempt) THEN, synchronously, still inside the same
/// catch block and before <c>Execute</c> returns, <c>Host.ReportStepError(workflow, step, ex)</c> --
/// which is exactly <c>IWorkflowHost.OnStepError?.Invoke(workflow, step, exception)</c>. Decompiling
/// the caller of <c>Execute</c>, <c>WorkflowCore.Services.BackgroundTasks.WorkflowConsumer.ProcessItem</c>,
/// confirms it persists the SAME <see cref="WorkflowInstance"/> reference (<c>PersistWorkflow(workflow, ...)</c>)
/// in a <c>finally</c> block immediately after <c>Execute</c> returns. So a synchronous mutation to
/// <c>workflow.Status</c> made inside an <c>OnStepError</c> subscriber is captured by the very next
/// persist, race-free, with no additional locking -- the escalation seam this class implements.
/// </para>
/// <para>
/// <b>Why suspend/terminate reuse the native handlers but compensate does not.</b> Decompiling
/// <c>WorkflowCore.Services.ErrorHandlers.SuspendHandler.Handle</c>/<c>TerminateHandler.Handle</c>
/// shows neither reads <c>WorkflowStep.ErrorBehavior</c> -- they unconditionally suspend/terminate --
/// so calling them again here (already-registered, DI-resolved via
/// <see cref="IEnumerable{IWorkflowErrorHandler}"/>, exactly as <c>WorkflowCore.Services.ExecutionResultProcessor</c>
/// itself does) correctly re-publishes their lifecycle events with no duplicated logic.
/// <c>CompensateHandler.Handle</c>, by contrast, opens with
/// <c>if ((workflowStep.ErrorBehavior ?? WorkflowErrorHandling.Compensate) != WorkflowErrorHandling.Compensate) { bubbleUpQueue.Enqueue(scopePointer); continue; }</c>
/// -- and here <c>step.ErrorBehavior</c> is <see cref="WorkflowErrorHandling.Retry"/> (this IS an
/// <c>onExhausted: compensate</c> escalation FROM a retry policy, not a native <c>behavior: compensate</c>
/// step), so calling the native handler as-is would silently no-op (bubble up, not compensate).
/// Temporarily flipping the shared, definition-scoped <c>WorkflowStep.ErrorBehavior</c> to force the
/// native handler down the right branch was rejected: a <c>WorkflowStep</c> instance is shared across
/// every concurrently-running instance of that workflow (one registered <c>WorkflowDefinition</c> per
/// id+version), so a transient flip would race any other in-flight execution of the same step. Instead
/// <see cref="Compensate"/> replicates only the (<c>ErrorBehavior</c>-independent) pointer bookkeeping
/// <c>CompensateHandler</c> itself performs, via the public, pure
/// <see cref="IExecutionPointerFactory.BuildCompensationPointer"/> -- confirmed by decompile to depend
/// on nothing but its own parameters, no <c>ErrorBehavior</c> gate.
/// </para>
/// </remarks>
public class StepErrorPolicyEnforcer
{
    private readonly IStepErrorPolicyStore _policyStore;
    private readonly IEnumerable<IWorkflowErrorHandler> _errorHandlers;
    private readonly IWorkflowRegistry _registry;
    private readonly IExecutionPointerFactory _pointerFactory;

    public StepErrorPolicyEnforcer(
        IStepErrorPolicyStore policyStore,
        IEnumerable<IWorkflowErrorHandler> errorHandlers,
        IWorkflowRegistry registry,
        IExecutionPointerFactory pointerFactory)
    {
        _policyStore = policyStore ?? throw new ArgumentNullException(nameof(policyStore));
        _errorHandlers = errorHandlers ?? throw new ArgumentNullException(nameof(errorHandlers));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _pointerFactory = pointerFactory ?? throw new ArgumentNullException(nameof(pointerFactory));
    }

    /// <summary>
    /// Matches <c>WorkflowCore.Interface.StepErrorEventHandler</c> -- attach directly:
    /// <c>host.OnStepError += enforcer.Handle;</c> (host/service responsibility, see this class's
    /// remarks). No-ops when the failed step has no <see cref="StepErrorPolicy"/> (no engine-enforced
    /// cap declared) or its <see cref="WorkflowCore.Models.ExecutionPointer.RetryCount"/> has not yet
    /// reached <see cref="StepErrorPolicy.MaxRetries"/> -- letting native <c>Retry</c> keep handling
    /// the attempt (it already has, by the time this fires; see this class's remarks on timing).
    /// </summary>
    public void Handle(WorkflowInstance workflow, WorkflowStep step, Exception exception)
    {
        if (!_policyStore.TryGet(workflow.WorkflowDefinitionId, workflow.Version, step.Id, out var policy)
            || policy is null)
        {
            return;
        }

        // v1: no loops/ForEach/sub-workflows in scope, so at most one pointer for this step id is
        // Failed at this instant (ExecutionResultProcessor.HandleStepException just set it, prior to
        // this handler firing -- see this class's remarks on timing).
        var pointer = workflow.ExecutionPointers
            .FirstOrDefault(p => p.StepId == step.Id && p.Status == PointerStatus.Failed);
        if (pointer is null || pointer.RetryCount < policy.MaxRetries)
        {
            return;
        }

        if (policy.OnExhausted == WorkflowErrorHandling.Compensate)
        {
            Compensate(workflow, pointer, policy);
            return;
        }

        // Suspend/Terminate: override the native retry-in-progress state (RetryCount already
        // incremented, SleepUntil already primed) by reusing the native handler for this behavior --
        // see this class's remarks for why that's safe here but not for Compensate.
        var def = _registry.GetDefinition(workflow.WorkflowDefinitionId, workflow.Version);
        var bubbleUpQueue = new Queue<ExecutionPointer>();
        foreach (var handler in _errorHandlers.Where(h => h.Type == policy.OnExhausted))
        {
            handler.Handle(workflow, def, pointer, step, exception, bubbleUpQueue);
        }
    }

    private void Compensate(WorkflowInstance workflow, ExecutionPointer pointer, StepErrorPolicy policy)
    {
        if (policy.CompensationStepId is not { } compensationStepId)
        {
            // The loader refuses to write a Compensate-onExhausted policy without a resolved
            // CompensationStepId (see SwitchyardDefinitionLoader.ApplyOnError) -- reaching this means
            // the store was populated by something other than the loader.
            throw new InvalidOperationException(
                "StepErrorPolicy declares onExhausted 'compensate' but has no CompensationStepId.");
        }

        var def = _registry.GetDefinition(workflow.WorkflowDefinitionId, workflow.Version);

        // Mirrors WorkflowCore.Services.ErrorHandlers.CompensateHandler's own pointer bookkeeping for
        // the single-step (no nested scope) case -- see this class's remarks for why the native
        // handler itself isn't called directly.
        pointer.Active = false;
        pointer.EndTime = DateTime.UtcNow;
        pointer.Status = PointerStatus.Compensated;

        var compensationPointer = _pointerFactory.BuildCompensationPointer(def, pointer, pointer, compensationStepId);
        workflow.ExecutionPointers.Add(compensationPointer);

        // workflow.Status is deliberately left as-is (Runnable): the new compensation pointer is a
        // normal Active/Pending pointer the engine picks up on its own next iteration, exactly like
        // native CompensateHandler leaves it -- compensation is a continuation, not a terminal state.
    }
}
