using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Corvus.Text.Json;
using Shokunin.Workflows.Loading;
using CorvusJsonSchema = Corvus.Text.Json.Validator.JsonSchema;

namespace Shokunin.Workflows.Metadata;

/// <summary>
/// Fail-fast validation for <see cref="WorkflowMetadata"/> on loaded or code-registered workflows:
/// enforces required descriptive fields, tag hygiene, valid offline Draft 2020-12 JSON Schemas,
/// and prevents workflows from declaring reserved <c>activity.*</c> emitted events.
/// </summary>
public static class WorkflowMetadataValidator
{
    private const string ReservedActivityEventPrefix = "activity.";

    private static readonly CorvusJsonSchema.Options OfflineOptions =
        new(allowFileSystemAndHttpResolution: false);

    private static readonly Lazy<CorvusJsonSchema> Draft202012MetaSchema = new(() =>
        CorvusJsonSchema.FromUri("https://json-schema.org/draft/2020-12/schema", OfflineOptions));

    public static void Validate(WorkflowMetadata? metadata, string workflowId)
    {
        if (metadata is null)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}' must declare 'metadata' with displayName, description, and category.");
        }

        if (string.IsNullOrWhiteSpace(metadata.DisplayName))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': metadata.displayName must not be empty or whitespace.");
        }

        if (string.IsNullOrWhiteSpace(metadata.Description))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': metadata.description must not be empty or whitespace.");
        }

        if (string.IsNullOrWhiteSpace(metadata.Category))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': metadata.category must not be empty or whitespace.");
        }

        if (metadata.Tags is not null)
        {
            var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tag in metadata.Tags)
            {
                if (string.IsNullOrWhiteSpace(tag))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': metadata.tags must not contain empty or whitespace entries.");
                }

                if (!seenTags.Add(tag))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': metadata.tags contains duplicate tag '{tag}'.");
                }
            }
        }

        if (metadata.InputSchema is not null)
        {
            ValidateJsonSchema(metadata.InputSchema, workflowId, "metadata.inputSchema");
        }

        if (metadata.OutputSchema is not null)
        {
            ValidateJsonSchema(metadata.OutputSchema, workflowId, "metadata.outputSchema");
        }

        if (metadata.EmittedEvents is not null)
        {
            var seenEvents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var evt in metadata.EmittedEvents)
            {
                if (evt is null || string.IsNullOrWhiteSpace(evt.Event))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': metadata.emittedEvents entries must declare a non-empty 'event' name.");
                }

                if (evt.Event.StartsWith(ReservedActivityEventPrefix, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': metadata.emittedEvents event '{evt.Event}' uses the reserved '{ReservedActivityEventPrefix}' prefix.");
                }

                if (!seenEvents.Add(evt.Event))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': metadata.emittedEvents contains duplicate event '{evt.Event}'.");
                }

                if (evt.PayloadSchema is not null)
                {
                    ValidateJsonSchema(evt.PayloadSchema, workflowId, $"metadata.emittedEvents['{evt.Event}'].payloadSchema");
                }
            }
        }
    }

    private static void ValidateJsonSchema(JsonObject schema, string workflowId, string fieldPath)
    {
        var schemaText = schema.ToJsonString();
        try
        {
            using var metaCollector = JsonSchemaResultsCollector.Create(JsonSchemaResultsLevel.Detailed);
            if (!Draft202012MetaSchema.Value.Validate(schemaText, metaCollector))
            {
                var errors = metaCollector.EnumerateResults()
                    .Where(r => !r.IsMatch)
                    .Select(r => $"{r.GetDocumentEvaluationLocationText()} {r.GetMessageText()}".Trim())
                    .Distinct()
                    .ToList();
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': '{fieldPath}' is not a valid JSON Schema: {string.Join("; ", errors)}");
            }

            _ = CorvusJsonSchema.FromText(
                schemaText,
                canonicalUri: $"urn:shokunin:workflow-schema:{Guid.NewGuid():N}",
                options: OfflineOptions);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': '{fieldPath}' is not a valid JSON Schema: {ex.Message}", ex);
        }
    }
}
