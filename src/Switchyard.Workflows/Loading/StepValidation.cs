using System;
using Microsoft.Extensions.DependencyInjection;
using Switchyard.Workflows.Paths;
using Switchyard.Workflows.Schemas;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Loading;

internal static class StepValidation
{
    /// <summary>
    /// Closes the "silently never constructs" footgun at load time instead of leaving it to stall the
    /// workflow at runtime. Decompiling <c>WorkflowCore.Models.WorkflowStep.ConstructBody</c> shows it
    /// does <c>serviceProvider.GetService(BodyType) ?? Activator.CreateInstance(BodyType)</c> (the
    /// Activator fallback requires a PUBLIC PARAMETERLESS constructor) -- so a step type with a
    /// constructor dependency that the consumer forgot to register in DI makes <c>GetService</c> return
    /// null, the parameterless <c>Activator</c> fallback throw, and the step body never get built: the
    /// workflow instance silently stalls at <see cref="WorkflowStatus.Runnable"/> forever, with no
    /// error and no page.
    /// </summary>
    /// <remarks>
    /// A step type is constructible if EITHER condition holds -- DI-registered (DI constructs it) OR
    /// parameterless-constructible (the Activator fallback constructs it); only when NEITHER holds does
    /// runtime construction actually fail, so only that case is rejected here. A parameterless-but-
    /// unregistered step type is perfectly fine (the common/default case for a JSON step with no
    /// constructor dependencies) and must NOT throw.
    /// </remarks>
    internal static void ValidateStepConstructible(
        IServiceProviderIsService serviceProviderIsService, Type stepBodyType, StepDefinition stepDefinition,
        string workflowId)
    {
        if (serviceProviderIsService.IsService(stepBodyType))
        {
            return;
        }

        if (stepBodyType.GetConstructor(Type.EmptyTypes) is not null)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Workflow '{workflowId}': step '{stepDefinition.Id}' resolves to step type " +
            $"'{stepBodyType.FullName}', which is neither registered in DI nor has a public " +
            "parameterless constructor. Workflow-core can construct a step body only by DI resolution " +
            "or via a parameterless Activator fallback -- with neither available, the workflow would " +
            "silently stall at runtime instead of failing. Register this step type in DI (it has " +
            "constructor dependencies), or give it a public parameterless constructor.");
    }

    /// <summary>
    /// Best-effort: validates <see cref="StepDefinition.OutputPath"/>'s SYNTAX against
    /// the same simple-dotted-location grammar <c>SchemaStep</c>'s private <c>WriteAtPath</c>/
    /// <c>ParseSimpleLocationPath</c> enforce at RUNTIME -- via the shared
    /// <see cref="SimpleLocationPathGrammar"/> -- moving a malformed <c>outputPath</c>'s failure from
    /// first EXECUTION to LOAD time.
    /// </summary>
    /// <remarks>
    /// <b>What this does NOT check:</b> this is
    /// syntax-only. It does not verify <c>outputPath</c> is semantically compatible with the step's
    /// OUTPUT schema, because there is no such compatibility to check in the first place --
    /// <c>outputPath</c> names WHERE in the workflow document the whole <c>TOutput</c> object gets
    /// written (a location in the ambient document), not a path INTO the OUTPUT schema itself, so no
    /// OUTPUT-schema property exists for it to resolve against. Nor does this (or anything else in
    /// this loader) validate <c>inputPath</c> against the step's INPUT schema: <c>inputPath</c> is a
    /// pluggable-language QUERY expression (JSONPath or JMESPath, filters/wildcards legitimately
    /// allowed for reads, unlike <c>outputPath</c>'s write-location grammar) evaluated against the
    /// ACCUMULATED workflow document built up by every preceding step's own output -- neither
    /// <see cref="Switchyard.Workflows.Binding.IPathBinder"/> nor <see cref="IStepSchemaProvider"/>
    /// expose a validate-only, document-shape-tracing, or example-generation API that would let this
    /// loader check an arbitrary <c>inputPath</c> expression against the INPUT schema without
    /// actually running it over real data (which load time, by definition, does not have).
    /// </remarks>
    internal static void ValidateOutputPathSyntax(StepDefinition stepDefinition, string workflowId)
    {
        var outputPath = stepDefinition.OutputPath;
        if (string.IsNullOrEmpty(outputPath))
        {
            return;
        }

        if (SimpleLocationPathGrammar.TryParse(outputPath, out _, out var failureReason))
        {
            return;
        }

        throw failureReason switch
        {
            SimpleLocationPathGrammar.FailureReason.MissingDollarPrefix => new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outputPath " +
                $"'{outputPath}', which is not a valid JSONPath location: it must start with '$'."),
            SimpleLocationPathGrammar.FailureReason.BareRoot => new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outputPath " +
                $"'{outputPath}', which selects the whole document. Omit outputPath instead of " +
                "using '$' to merge the output at root."),
            SimpleLocationPathGrammar.FailureReason.InvalidCharacters => new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outputPath " +
                $"'{outputPath}', which is not a simple JSONPath location -- filters, wildcards, and " +
                "array indexers are query constructs and are not valid write targets."),
            SimpleLocationPathGrammar.FailureReason.MissingDotAfterDollar => new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outputPath " +
                $"'{outputPath}', which is not a valid JSONPath location: expected '.' after '$'."),
            _ => new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares outputPath " +
                $"'{outputPath}', which does not name any property."),
        };
    }
}
