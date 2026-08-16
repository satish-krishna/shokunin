using System;
using System.Collections.Generic;
using Switchyard.Workflows.ErrorHandling;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Loading;

internal static class OnErrorApplier
{
    /// <summary>
    /// The straightforward native <c>onError</c> mapping: <c>behavior</c>
    /// -&gt; <see cref="WorkflowStep.ErrorBehavior"/> (parsed against the decompiled
    /// <see cref="WorkflowErrorHandling"/> enum -- <c>Retry</c>/<c>Suspend</c>/<c>Terminate</c>/
    /// <c>Compensate</c>), <c>retryInterval</c> -&gt; <see cref="WorkflowStep.RetryInterval"/>, and
    /// <c>compensateWith</c> -&gt; <see cref="WorkflowStep.CompensationStepId"/> (resolved from the
    /// JSON's string stepId to its int id via the same <paramref name="idsByStringId"/> map used for
    /// <c>next</c>/<c>outcomes</c> targets -- decompiling <c>WorkflowStep.CompensationStepId</c>
    /// (<c>WorkflowCore.Models.WorkflowStep</c>, WorkflowCore.dll 3.14.0, ilspycmd) confirms it is a
    /// plain <c>int?</c>, exactly like <c>IStepOutcome.NextStep</c>).
    /// <para>
    /// The engine-enforced <c>maxRetries</c> cap (ADR-0008): when
    /// <paramref name="stepDefinition"/> declares <c>behavior: retry</c> AND a <c>maxRetries</c>, this
    /// also writes a <see cref="StepErrorPolicy"/> into <paramref name="stepErrorPolicyStore"/> keyed
    /// by <c>(workflowId, workflowVersion, intId)</c> -- native <see cref="WorkflowStep"/> has no
    /// <c>MaxRetries</c>/<c>OnExhausted</c> property to carry this on (decompile-confirmed: its only
    /// error-related members are <c>ErrorBehavior</c>/<c>RetryInterval</c>/<c>CompensationStepId</c>),
    /// so the cap lives in this app-registered store instead, read back at runtime by
    /// <see cref="Switchyard.Workflows.ErrorHandling.StepErrorPolicyEnforcer"/> from a host-attached
    /// <c>IWorkflowHost.OnStepError</c> subscription (this loader itself still never touches a host,
    /// per ADR-0001). <c>onExhausted</c> defaults to <see cref="WorkflowErrorHandling.Suspend"/> and
    /// is fail-fast validated against <c>suspend</c>/<c>terminate</c>/<c>compensate</c>
    /// (never <c>retry</c> -- that would be a cap escalating back into the very thing it caps).
    /// <c>onExhausted: compensate</c> reuses <c>compensateWith</c> (v1 has only one compensation
    /// target per step) and fails fast if it's absent.
    /// </para>
    /// </summary>
    internal static void ApplyOnError(
        WorkflowStep step,
        int intId,
        StepDefinition stepDefinition,
        IReadOnlyDictionary<string, int> idsByStringId,
        string workflowId,
        int workflowVersion,
        IStepErrorPolicyStore stepErrorPolicyStore)
    {
        var onError = stepDefinition.OnError!;

        if (!Enum.TryParse<WorkflowErrorHandling>(onError.Behavior, ignoreCase: true, out var behavior))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares onError.behavior " +
                $"'{onError.Behavior}', which is not one of retry/suspend/compensate/terminate.");
        }

        step.ErrorBehavior = behavior;
        step.RetryInterval = onError.RetryInterval;

        int? compensateIntId = null;
        if (!string.IsNullOrEmpty(onError.CompensateWith))
        {
            if (!idsByStringId.TryGetValue(onError.CompensateWith, out var resolvedCompensateIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares onError.compensateWith " +
                    $"'{onError.CompensateWith}', which does not match any step id in this workflow.");
            }

            compensateIntId = resolvedCompensateIntId;
            step.CompensationStepId = compensateIntId;
        }

        // Symmetric to the onExhausted:compensate check below -- native
        // `behavior: compensate` with no compensateWith target leaves CompensationStepId null, and
        // CompensateHandler has nothing to compensate WITH. Reject at load rather than let it reach
        // that state at runtime.
        if (behavior == WorkflowErrorHandling.Compensate && compensateIntId is null)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares onError.behavior " +
                "'compensate' but no onError.compensateWith target to compensate with.");
        }

        if (behavior != WorkflowErrorHandling.Retry || !onError.MaxRetries.HasValue)
        {
            return;
        }

        var onExhausted = ParseOnExhausted(onError.OnExhausted, stepDefinition, workflowId);

        int? exhaustedCompensationStepId = null;
        if (onExhausted == WorkflowErrorHandling.Compensate)
        {
            if (compensateIntId is null)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares onError.onExhausted " +
                    "'compensate' but no onError.compensateWith target to compensate with.");
            }

            exhaustedCompensationStepId = compensateIntId;
        }

        stepErrorPolicyStore.Set(
            workflowId, workflowVersion, intId,
            new StepErrorPolicy(onError.MaxRetries.Value, onExhausted, exhaustedCompensationStepId));
    }

    /// <summary>
    /// Resolves <c>onError.onExhausted</c> -- null/empty defaults to
    /// <see cref="WorkflowErrorHandling.Suspend"/>; otherwise fail-fast parses it, rejecting
    /// <see cref="WorkflowErrorHandling.Retry"/> (not one of the spec's three valid onExhausted
    /// values) as clearly as an unrecognized string.
    /// </summary>
    private static WorkflowErrorHandling ParseOnExhausted(
        string? rawOnExhausted, StepDefinition stepDefinition, string workflowId)
    {
        if (string.IsNullOrEmpty(rawOnExhausted))
        {
            return WorkflowErrorHandling.Suspend;
        }

        if (!Enum.TryParse<WorkflowErrorHandling>(rawOnExhausted, ignoreCase: true, out var onExhausted)
            || onExhausted == WorkflowErrorHandling.Retry)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares onError.onExhausted " +
                $"'{rawOnExhausted}', which is not one of suspend/terminate/compensate.");
        }

        return onExhausted;
    }
}
