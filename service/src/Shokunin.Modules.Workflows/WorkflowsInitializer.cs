using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using WorkflowCore.Interface;

namespace Shokunin.Modules.Workflows;

/// <summary>Owns the workflow-core host lifecycle inside the chassis. workflow-core's AddWorkflow
/// registers IWorkflowHost but starts nothing; the host must be started by hand, so this hosted
/// service does it — attaching the library's maxRetries enforcer and starting the host. The scoped
/// JObject Bson serializer the Mongo provider needs (ADR-0006) is registered by the Mongo adapter
/// itself now (Shokunin.Persistence.Mongo.MongoPersistenceRegistration.AddMongoPersistence, called
/// from MongoTriagePersistenceModule's Register -- which, like every module's Register, runs before
/// WebApplicationBuilder.Build(), well before this hosted service's StartAsync), so this type no
/// longer calls ScopedWorkflowDataSerialization.EnsureRegistered() directly (ADR-0021's
/// persistence-provider-rework Task 5: removing the now-redundant direct call is cleanup, not a
/// behavior change -- EnsureRegistered is idempotent).</summary>
internal sealed class WorkflowsInitializer(
    IWorkflowHost host,
    IWorkflowRegistry registry,
    ShokuninDefinitionLoader loader,
    StepErrorPolicyEnforcer enforcer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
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
