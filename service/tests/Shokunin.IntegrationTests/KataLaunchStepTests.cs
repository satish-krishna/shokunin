using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Proves <c>KataLaunchStep</c> (the launch half of the kata step, Task 8): binds the run-spec
/// from Data, calls <c>IKataLauncher.Launch</c> with a deterministic correlation key, and writes
/// that key back to Data at camelCase <c>correlationKey</c> -- the exact JSONPath Task 9's
/// downstream <c>waitFor</c> step reads (<c>$.kata.correlationKey</c>). Runs on workflow-core's
/// default in-memory persistence provider (mirrors the engine's
/// <c>InMemoryPersistenceTests.BuildHost</c> pattern) -- no Mongo needed since KataLaunchStep has
/// no persistence dependency of its own, only the recording <see cref="RecordingKataLauncher"/>.
/// </summary>
public class KataLaunchStepTests
{
    /// <summary>Recording fake: captures the last (spec, key) pair passed to Launch. Deliberately
    /// simpler than the publishing <c>FakeKataLauncher</c> (Task 7) -- this launch-only workflow has
    /// no <c>waitFor</c> step, so it completes right after the launch step; no event publish needed.</summary>
    private sealed class RecordingKataLauncher : IKataLauncher
    {
        public KataRunSpec? LastSpec { get; private set; }
        public string? LastKey { get; private set; }

        public void Launch(KataRunSpec spec, string correlationKey)
        {
            LastSpec = spec;
            LastKey = correlationKey;
        }
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string workflowId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(workflowId);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated)
            {
                return instance;
            }
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("Workflow instance was never persisted.");
    }

    private static ServiceProvider BuildHost(
        IBinderRegistry registry, IStepTypeRegistry stepTypes, RecordingKataLauncher launcher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(); // no .UseMongoDB(...) -> workflow-core's default in-memory persistence provider
        services.AddSingleton(registry);
        services.AddSingleton(stepTypes);
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<IKataLauncher>(launcher);
        services.AddTransient<KataLaunchStep>();

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Launch_step_calls_launcher_and_writes_correlation_key_to_data()
    {
        const string json = """
        {
          "id": "kata-launch-only",
          "version": 1,
          "steps": [
            { "id": "launch", "stepType": "kata-launch", "inputPath": "$.spec", "outputPath": "$.kata" }
          ]
        }
        """;

        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["kata-launch"] = typeof(KataLaunchStep),
        });
        var launcher = new RecordingKataLauncher();

        using var provider = BuildHost(registry, stepTypes, launcher);
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var definition = loader.Load(json);

        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var seed = new JsonObject
            {
                ["spec"] = new JsonObject
                {
                    ["task"] = "triage",
                    ["workdir"] = "/repo",
                    ["skills"] = new JsonArray("triage-alert"),
                    ["maxTurns"] = 8,
                    ["timeoutSecs"] = 600,
                },
            };
            var workflowId = await host.StartWorkflow("kata-launch-only", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            var data = instance.Data.Should().BeOfType<JsonObject>().Subject;

            // The recording launcher captured the bound spec, correctly.
            launcher.LastSpec.Should().NotBeNull();
            launcher.LastSpec!.Task.Should().Be("triage");
            launcher.LastSpec!.Workdir.Should().Be("/repo");
            launcher.LastSpec!.Skills.Should().ContainSingle().Which.Should().Be("triage-alert");
            launcher.LastSpec!.MaxTurns.Should().Be(8);
            launcher.LastSpec!.TimeoutSecs.Should().Be(600);

            // The key landed at camelCase $.kata.correlationKey -- the exact casing Task 9's waitFor
            // step reads via JSONPath (case-sensitive). Without the [JsonProperty] fix this would be
            // PascalCase $.kata.CorrelationKey and this assertion would fail.
            var correlationKey = data["kata"]!["correlationKey"]!.GetValue<string>();
            correlationKey.Should().NotBeNullOrEmpty();

            // Same key reached both the launcher call and Data -- one computation, one truth.
            launcher.LastKey.Should().Be(correlationKey);
        }
        finally
        {
            host.Stop();
        }
    }
}
