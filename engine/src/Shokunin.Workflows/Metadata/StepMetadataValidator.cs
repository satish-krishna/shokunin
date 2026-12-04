using System;
using System.Collections.Generic;

namespace Shokunin.Workflows.Metadata;

/// <summary>
/// Fail-fast validation for <see cref="StepMetadata"/> instances supplied by <see cref="IStepMetadata"/>
/// implementations or explicit host step registrations.
/// </summary>
public static class StepMetadataValidator
{
    public static void Validate(StepMetadata metadata, string contextName)
    {
        if (metadata is null)
        {
            throw new InvalidOperationException(
                $"Step '{contextName}' returned null StepMetadata. Every registered step must provide non-null metadata.");
        }

        if (string.IsNullOrWhiteSpace(metadata.DisplayName))
        {
            throw new InvalidOperationException(
                $"Step '{contextName}' has a blank StepMetadata.DisplayName. DisplayName is required.");
        }

        if (string.IsNullOrWhiteSpace(metadata.Description))
        {
            throw new InvalidOperationException(
                $"Step '{contextName}' has a blank StepMetadata.Description. Description is required.");
        }

        if (string.IsNullOrWhiteSpace(metadata.Category))
        {
            throw new InvalidOperationException(
                $"Step '{contextName}' has a blank StepMetadata.Category. Category is required.");
        }

        if (!metadata.Deprecated && !string.IsNullOrWhiteSpace(metadata.DeprecationReason))
        {
            throw new InvalidOperationException(
                $"Step '{contextName}' sets StepMetadata.DeprecationReason while Deprecated is false.");
        }

        if (metadata.Tags is not null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tag in metadata.Tags)
            {
                if (string.IsNullOrWhiteSpace(tag))
                {
                    throw new InvalidOperationException(
                        $"Step '{contextName}' contains a blank entry in StepMetadata.Tags.");
                }

                if (!seen.Add(tag))
                {
                    throw new InvalidOperationException(
                        $"Step '{contextName}' contains duplicate tag '{tag}' in StepMetadata.Tags.");
                }
            }
        }

        if (metadata.DefaultOutcomePath is not null && string.IsNullOrWhiteSpace(metadata.DefaultOutcomePath))
        {
            throw new InvalidOperationException(
                $"Step '{contextName}' sets StepMetadata.DefaultOutcomePath to whitespace. Omit it (null) or provide a path.");
        }

        if (metadata.Extensions is not null)
        {
            foreach (var key in metadata.Extensions.Keys)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new InvalidOperationException(
                        $"Step '{contextName}' contains a blank key in StepMetadata.Extensions.");
                }
            }
        }
    }
}
