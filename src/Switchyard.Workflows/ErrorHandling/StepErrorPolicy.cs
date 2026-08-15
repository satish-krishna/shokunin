using WorkflowCore.Models;

namespace Switchyard.Workflows.ErrorHandling;

/// <summary>
/// The engine-enforced retry-cap policy for one step of one registered workflow definition version
/// (spec §4.2 <c>onError.maxRetries</c>/<c>onExhausted</c>, ADR-0008). Has no native Workflow-Core
/// equivalent -- <see cref="SwitchyardDefinitionLoader"/> writes one of these into
/// <see cref="IStepErrorPolicyStore"/> for every step whose <c>onError.behavior</c> is
/// <see cref="WorkflowErrorHandling.Retry"/> and declares a <c>maxRetries</c>;
/// <see cref="StepErrorPolicyEnforcer"/> reads it back at runtime from an
/// <c>IWorkflowHost.OnStepError</c> subscription to decide whether/how to escalate.
/// </summary>
/// <param name="MaxRetries">
/// The cap on <see cref="WorkflowCore.Models.ExecutionPointer.RetryCount"/> (spec §4.2
/// <c>onError.maxRetries</c>). Native <c>Retry</c> is uncapped (ADR-0008) -- this is what bounds it.
/// </param>
/// <param name="OnExhausted">
/// The escalation behavior once <see cref="MaxRetries"/> is reached (spec §4.2
/// <c>onError.onExhausted</c>, default <see cref="WorkflowErrorHandling.Suspend"/> -- the loader
/// resolves the default before constructing this record, so this field is always one of
/// <see cref="WorkflowErrorHandling.Suspend"/>/<see cref="WorkflowErrorHandling.Terminate"/>/
/// <see cref="WorkflowErrorHandling.Compensate"/>, never <see cref="WorkflowErrorHandling.Retry"/>).
/// </param>
/// <param name="CompensationStepId">
/// The resolved int step id to compensate to when <see cref="OnExhausted"/> is
/// <see cref="WorkflowErrorHandling.Compensate"/> (from <c>onError.compensateWith</c>, the same field
/// <c>behavior: compensate</c> uses -- v1 has only one compensation target per step). Null for the
/// <see cref="WorkflowErrorHandling.Suspend"/>/<see cref="WorkflowErrorHandling.Terminate"/> cases.
/// </param>
public sealed record StepErrorPolicy(int MaxRetries, WorkflowErrorHandling OnExhausted, int? CompensationStepId);
