namespace Switchyard.Workflows.ErrorHandling;

/// <summary>
/// App-level store mapping <c>(workflowDefinitionId, version, stepId)</c> -&gt; the step's
/// <see cref="StepErrorPolicy"/> (spec §4.2/ADR-0008's engine-enforced <c>maxRetries</c> cap). Same
/// shape as <c>Switchyard.Workflows.Loading.IStepTypeRegistry</c>/
/// <c>Switchyard.Workflows.Binding.IBinderRegistry</c>: register a single implementation as a DI
/// singleton (it must outlive and be shared across every <c>SwitchyardDefinitionLoader.Load</c> call
/// and every workflow execution). <see cref="SwitchyardDefinitionLoader"/> is the only writer (at
/// load time); <c>Switchyard.Workflows.ErrorHandling.StepErrorPolicyEnforcer</c> is the only reader
/// (at runtime, from an <c>IWorkflowHost.OnStepError</c> subscription).
/// <para>
/// Deliberately keyed by the int step id workflow-core actually routes on (not the JSON string id) --
/// the same trap-2 concern <c>SwitchyardDefinitionLoader</c>'s remarks document for <c>next</c>/
/// <c>outcomes</c>/<c>compensateWith</c> targets. <c>version</c> is included because a
/// <c>WorkflowDefinition</c> is keyed by <c>Id</c> + <c>Version</c> in workflow-core's own registry
/// (<c>IWorkflowRegistry.RegisterWorkflow</c>/<c>GetDefinition</c>), and a step's int id is only
/// unique within one definition version, not across versions.
/// </para>
/// </summary>
public interface IStepErrorPolicyStore
{
    /// <summary>
    /// Records <paramref name="policy"/> for the given step. Called by
    /// <see cref="SwitchyardDefinitionLoader"/> at load time; overwrites any existing entry for the
    /// same key (re-loading the same definition version is idempotent, matching this project's other
    /// re-registration patterns).
    /// </summary>
    void Set(string workflowDefinitionId, int version, int stepId, StepErrorPolicy policy);

    /// <summary>
    /// Looks up the policy for the given step. Returns <c>false</c> (with <paramref name="policy"/>
    /// null) when the step has no engine-enforced retry cap -- e.g. it declared no <c>onError</c>, a
    /// non-<c>retry</c> <c>behavior</c>, or a <c>retry</c> behavior with no <c>maxRetries</c> (native,
    /// uncapped retry governs those cases instead; see ADR-0008).
    /// </summary>
    bool TryGet(string workflowDefinitionId, int version, int stepId, out StepErrorPolicy? policy);
}
