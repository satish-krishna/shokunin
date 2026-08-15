using System;
using System.Collections.Concurrent;

namespace Switchyard.Workflows.ErrorHandling;

/// <summary>
/// Default <see cref="IStepErrorPolicyStore"/> implementation: a thread-safe in-memory table keyed by
/// <c>(workflowDefinitionId, version, stepId)</c>. <see cref="ConcurrentDictionary{TKey,TValue}"/>
/// because <see cref="Switchyard.Workflows.ErrorHandling.StepErrorPolicyEnforcer"/> reads it from an
/// <c>IWorkflowHost.OnStepError</c> subscriber, which workflow-core's background workers can invoke
/// concurrently across multiple in-flight workflow instances -- ordinary <see cref="Dictionary{TKey,TValue}"/>
/// is not safe under that concurrent-read (and, across re-<c>Load</c>s, concurrent-write) access.
/// </summary>
public class StepErrorPolicyStore : IStepErrorPolicyStore
{
    private readonly ConcurrentDictionary<(string WorkflowDefinitionId, int Version, int StepId), StepErrorPolicy> _policies = new();

    /// <inheritdoc />
    public void Set(string workflowDefinitionId, int version, int stepId, StepErrorPolicy policy)
    {
        ArgumentException.ThrowIfNullOrEmpty(workflowDefinitionId);
        ArgumentNullException.ThrowIfNull(policy);

        _policies[(workflowDefinitionId, version, stepId)] = policy;
    }

    /// <inheritdoc />
    public bool TryGet(string workflowDefinitionId, int version, int stepId, out StepErrorPolicy? policy)
    {
        return _policies.TryGetValue((workflowDefinitionId, version, stepId), out policy);
    }
}
