using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Shokunin.Modules.Definitions.Domain;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Hosting;

/// <summary>
/// Registers catalog-loaded <see cref="WorkflowDefinition"/> instances with WorkflowCore's
/// <see cref="IWorkflowRegistry"/>, synchronizing replacement when a newly published catalog version
/// updates an existing <c>(id, version)</c> pair.
/// </summary>
internal sealed class CatalogWorkflowRegistrar(
    IWorkflowRegistry registry,
    ILogger<CatalogWorkflowRegistrar> logger) : IWorkflowDefinitionRegistrar
{
    private readonly object _gate = new();

    public void Register(WorkflowDefinition definition, bool replaceExisting)
    {
        ArgumentNullException.ThrowIfNull(definition);

        lock (_gate)
        {
            var exists = registry.IsRegistered(definition.Id, definition.Version);
            if (exists && !replaceExisting)
            {
                return;
            }

            if (exists)
            {
                registry.DeregisterWorkflow(definition.Id, definition.Version);
            }

            registry.RegisterWorkflow(definition);
            logger.LogInformation(
                "Registered workflow definition '{WorkflowId}' version {Version} in WorkflowCore registry (replaced={Replaced}).",
                definition.Id,
                definition.Version,
                exists);
        }
    }
}
