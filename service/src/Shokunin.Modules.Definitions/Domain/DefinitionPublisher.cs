using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Loading;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>
/// Validates a draft through the real engine loader for its kind, then hands it to the store. A
/// definition that cannot load never enters the catalog, so a successful GET always returns something
/// loadable — the alternative pushes the failure into Slice 2's runtime, where it surfaces as a
/// dispatch fault instead of a 400 at the moment someone published it.
/// </summary>
/// <remarks>
/// <para>
/// A domain service rather than logic inlined into the POST endpoint, because it has two callers: the
/// endpoint and the Workflows module's startup seeder. One caller would not justify the type.
/// </para>
/// <para>
/// It lives in Domain/ because this module has no Application/ layer and does not grow one to hold a
/// single class. Referencing the engine loaders from Domain/ is legal: the layer map forbids
/// *.Domain reaching *.Application, *.Transport, and *.Infrastructure, and an engine assembly is none
/// of those.
/// </para>
/// <para>
/// The catch is broad on purpose, and narrow in scope: it wraps ONE call, the loader's, whose entire
/// contract is "throw on anything wrong with this JSON". ShokuninDefinitionLoader and StatechartLoader
/// each throw more than one exception type (StatechartLoadException, JsonException from a malformed
/// document, ArgumentException from an empty one, and whatever NJsonSchema surfaces from a bad
/// dataSchema), and enumerating them here would go stale the first time a loader gained a new
/// validation. Every one of them means the same thing to a caller: this definition is not valid.
/// </para>
/// </remarks>
public sealed class DefinitionPublisher(
    IDefinitionStore store,
    ShokuninDefinitionLoader workflowLoader,
    StatechartLoader statechartLoader,
    IWorkflowDefinitionRegistrar? workflowRegistrar = null)
{
    public async Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        var idValidation = DefinitionId.Validate(draft.Id);
        if (!idValidation.IsSuccess)
        {
            return idValidation.Error!;
        }

        if (string.IsNullOrWhiteSpace(draft.Text))
        {
            return Result<PublishOutcome>.Failure(
                Error.Validation("definition text must be a non-empty string"));
        }

        WorkflowCore.Models.WorkflowDefinition? loadedWorkflow = null;
        try
        {
            switch (draft.Kind)
            {
                case DefinitionKind.Workflow:
                    loadedWorkflow = workflowLoader.Load(draft.Text);
                    break;
                case DefinitionKind.Statechart:
                    statechartLoader.Load(draft.Text);
                    break;
                default:
                    return Result<PublishOutcome>.Failure(
                        Error.Validation($"unknown definition kind '{draft.Kind}'"));
            }
        }
        catch (Exception ex)
        {
            return Result<PublishOutcome>.Failure(
                Error.Validation($"definition did not load: {ex.Message}"));
        }

        var published = await store.Publish(draft, ct);
        if (published.IsSuccess && loadedWorkflow is not null && workflowRegistrar is not null)
        {
            workflowRegistrar.Register(loadedWorkflow, replaceExisting: published.Value!.Created);
        }

        return published;
    }
}
