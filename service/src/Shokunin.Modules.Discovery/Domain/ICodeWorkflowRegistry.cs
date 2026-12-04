using System;
using System.Collections.Generic;
using System.Linq;
using Shokunin.Statecharts.Durable;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Metadata;
using WorkflowCore.Models;

namespace Shokunin.Modules.Discovery.Domain;

/// <summary>
/// A code-registered workflow definition paired with its mandatory <see cref="WorkflowMetadata"/>
/// so hosts that register programmatic workflows via <c>IShokuninBuilder.AddWorkflow</c> surface
/// them alongside catalog-persisted workflows in discovery.
/// </summary>
public sealed record CodeWorkflowRegistration(
    WorkflowDefinition Definition,
    WorkflowMetadata Metadata,
    string? InputLanguage = null,
    IReadOnlyList<string>? ReferencedStepTypes = null);

/// <summary>
/// Registry of explicitly host-registered code workflows exposed to discovery. Internal statechart
/// plumbing workflows are excluded by construction.
/// </summary>
public interface ICodeWorkflowRegistry
{
    IReadOnlyCollection<CodeWorkflowRegistration> GetAll();

    bool TryGet(string id, int? version, out CodeWorkflowRegistration? registration);
}

public sealed class CodeWorkflowRegistry : ICodeWorkflowRegistry
{
    internal static readonly HashSet<string> InternalWorkflowIds = new(StringComparer.Ordinal)
    {
        TransitionWorkflow.Id,
        EscalationTimerWorkflow.Id,
        EscalationBridgeWorkflow.Id,
    };

    private readonly IReadOnlyList<CodeWorkflowRegistration> _registrations;

    public CodeWorkflowRegistry(IEnumerable<CodeWorkflowRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);

        var list = new List<CodeWorkflowRegistration>();
        var seen = new HashSet<(string Id, int Version)>();

        foreach (var entry in registrations)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentNullException.ThrowIfNull(entry.Definition);

            if (string.IsNullOrWhiteSpace(entry.Definition.Id))
            {
                throw new ArgumentException("Code workflow definition id is required.", nameof(registrations));
            }

            if (InternalWorkflowIds.Contains(entry.Definition.Id))
            {
                throw new ArgumentException(
                    $"Workflow id '{entry.Definition.Id}' is reserved for internal Shokunin statechart plumbing.",
                    nameof(registrations));
            }

            WorkflowMetadataValidator.Validate(entry.Metadata, entry.Definition.Id);

            if (!seen.Add((entry.Definition.Id, entry.Definition.Version)))
            {
                throw new ArgumentException(
                    $"Duplicate code workflow registration for '{entry.Definition.Id}' version {entry.Definition.Version}.",
                    nameof(registrations));
            }

            list.Add(entry);
        }

        _registrations = list;
    }

    public IReadOnlyCollection<CodeWorkflowRegistration> GetAll() => _registrations;

    public bool TryGet(string id, int? version, out CodeWorkflowRegistration? registration)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            registration = null;
            return false;
        }

        var matches = _registrations.Where(r => string.Equals(r.Definition.Id, id, StringComparison.Ordinal));
        registration = version is null
            ? matches.OrderByDescending(r => r.Definition.Version).FirstOrDefault()
            : matches.FirstOrDefault(r => r.Definition.Version == version.Value);

        return registration is not null;
    }
}
