using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
    StepErrorPolicyEnforcer enforcer,
    ILogger<WorkflowsInitializer> logger) : IHostedService
{
    private bool _started;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registry.RegisterWorkflow(loader.Load(ReadEmbeddedDefinition("triage-workflow.json")));

        host.OnStepError += enforcer.Handle;
        host.Start();
        _started = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        // Skip Stop() entirely when StartAsync never completed: workflow-core's own background
        // tasks (including the one below) are only wired up inside WorkflowHost.StartAsync, so
        // calling Stop() beforehand has nothing valid to tear down.
        if (!_started)
        {
            return Task.CompletedTask;
        }

        try
        {
            host.Stop();
        }
        catch (Exception ex) when (IsKnownTeardownRace(ex))
        {
            // workflow-core 3.14.0's WorkflowCore.Services.LifeCycleEventPublisher.Stop() calls
            // `_dispatchTask.Wait()` unconditionally; under a teardown race that field can be null,
            // which throws here. Confirmed by decompiling WorkflowCore.dll 3.14.0: EnableLifeCycleEventsPublisher
            // (WorkflowOptions) only gates whether PublishNotification enqueues an event -- it does
            // not gate whether the publisher is registered as an IBackgroundTask or whether
            // Start()/Stop() run, so there is no supported WorkflowOptions flag that removes this
            // component (CLAUDE.md's never-fork-workflow-core rule leaves no other public
            // extension point to reach it). Reproduced on Linux CI, GitHub Actions run 32614300433
            // (Shokunin.IntegrationTests.CurrentUserTests.Actor_header_is_ignored_when_the_flag_is_off
            // and ErrorContractTests.A_malformed_instance_id_is_problem_details), both failing only
            // in teardown after their own assertions had already passed. Logged, not silently
            // swallowed, so a genuinely new teardown failure mode stays visible.
            logger.LogWarning(ex, "Ignored a known workflow-core 3.14.0 LifeCycleEventPublisher.Stop() teardown race.");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// True only for the workflow-core teardown race described at the call site. The thrown type
    /// matters here: IWorkflowHost.Stop() is a synchronous wrapper over StopAsync(...).Wait(), and
    /// Task.Wait() re-throws inside an AggregateException rather than surfacing the original. A
    /// first attempt at this guard caught NullReferenceException alone and did nothing, because
    /// the exception actually leaving Stop() is an AggregateException wrapping it (GitHub Actions
    /// run 32615311978). Every inner exception must be a NullReferenceException, so a teardown
    /// that fails for any other reason still propagates.
    /// </summary>
    private static bool IsKnownTeardownRace(Exception ex) => ex switch
    {
        NullReferenceException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Count > 0
            && aggregate.Flatten().InnerExceptions.All(inner => inner is NullReferenceException),
        _ => false,
    };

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
