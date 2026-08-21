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
/// service does it — attaching the library's maxRetries enforcer and starting the host. Whatever
/// provider-specific setup persistence needs (for Mongo: the scoped JObject Bson serializer,
/// ADR-0006) is owned by the selected provider's adapter, called explicitly at the composition
/// root (Shokunin.Host's Program.cs, ADR-0021 / persistence-provider-rework Task 8) before
/// WebApplicationBuilder.Build() -- well before this hosted service's StartAsync -- so this type
/// does not call ScopedWorkflowDataSerialization.EnsureRegistered() or any other provider-specific
/// setup directly.</summary>
internal sealed class WorkflowsInitializer(
    IWorkflowHost host,
    IWorkflowRegistry registry,
    ShokuninDefinitionLoader loader,
    StepErrorPolicyEnforcer enforcer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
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
