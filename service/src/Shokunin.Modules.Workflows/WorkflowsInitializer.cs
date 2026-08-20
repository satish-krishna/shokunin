using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Persistence;
using WorkflowCore.Interface;

namespace Shokunin.Modules.Workflows;

/// <summary>Owns the workflow-core host lifecycle inside the chassis. workflow-core's AddWorkflow
/// registers IWorkflowHost but starts nothing; the host must be started by hand, so this hosted
/// service does it — after registering the Bson serializer the Mongo provider needs and attaching
/// the library's maxRetries enforcer.</summary>
internal sealed class WorkflowsInitializer(
    IWorkflowHost host,
    IWorkflowRegistry registry,
    ShokuninDefinitionLoader loader,
    StepErrorPolicyEnforcer enforcer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Must run before the first Mongo persist. Scopes a JObject Bson serializer to
        // WorkflowInstance.Data only (ADR-0006). Safe here: no instance is persisted until an
        // endpoint starts one, which is after startup completes.
        ScopedWorkflowDataSerialization.EnsureRegistered();

        registry.RegisterWorkflow(loader.Load(ReadEmbeddedDefinition("toy-workflow.json")));
        registry.RegisterWorkflow(loader.Load(ReadEmbeddedDefinition("triage-workflow.json")));

        host.OnStepError += enforcer.Handle;
        host.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        host.Stop();
        return Task.CompletedTask;
    }

    private static string ReadEmbeddedDefinition(string fileName)
    {
        var assembly = typeof(WorkflowsInitializer).Assembly;
        var resourceName = $"Shokunin.Modules.Workflows.{fileName}";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
