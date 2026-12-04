using System.Collections.Generic;

namespace Shokunin.Workflows.Metadata;

/// <summary>
/// Author-supplied descriptive metadata for a workflow step, exposed by discovery endpoints and
/// in-process builder APIs without instantiating the step body.
/// </summary>
public sealed record StepMetadata(
    string DisplayName,
    string Description,
    string Category,
    IReadOnlyList<string>? Tags = null,
    string? Version = null,
    string? Icon = null,
    string? DocumentationUrl = null,
    bool Deprecated = false,
    string? DeprecationReason = null,
    string? DefaultOutcomePath = null,
    IReadOnlyDictionary<string, string>? Extensions = null);

/// <summary>
/// Mandatory static metadata contract for Shokunin workflow steps. Implementing this interface lets
/// registration and discovery read step metadata from the CLR <see cref="System.Type"/> without
/// constructing the step body (preserving ADR-0026 DI constructor injection).
/// </summary>
public interface IStepMetadata
{
    static abstract StepMetadata Metadata { get; }
}
