using WorkflowCore.Models;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>
/// Registers a validated <see cref="WorkflowDefinition"/> with the running WorkflowCore registry
/// once it has been persisted in the definition catalog. Implemented by <c>Shokunin.Hosting</c> so
/// workflows published via <see cref="DefinitionPublisher"/> become immediately runnable as
/// statechart activities or direct workflow executions.
/// </summary>
public interface IWorkflowDefinitionRegistrar
{
    void Register(WorkflowDefinition definition, bool replaceExisting);
}
