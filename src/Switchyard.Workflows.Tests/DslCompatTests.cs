using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Services.DefinitionStorage;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Proves spec §9.3: WorkflowCore.DSL 3.14.0's <c>IDefinitionLoader</c> still loads and runs a
/// JSON-sourced workflow definition when <c>System.Linq.Dynamic.Core</c> — a package the DSL
/// transitively depends on at 1.3.0, and evaluates every scalar <c>Inputs</c> value through — is
/// forced to 1.6.0 (the CVE-2024-51417 fix) via an explicit <c>PackageReference</c> override in
/// <c>Switchyard.Workflows.Tests.csproj</c>. Switchyard's real loader (later tasks) bypasses dynamic-LINQ
/// entirely, but the DSL itself is kept for control structures, so this coexistence must hold.
///
/// <para>
/// This test deliberately defines NO <c>Inputs</c> on its step — it exists only to prove the DSL
/// pipeline (JSON string → <see cref="IDefinitionLoader.LoadDefinition"/> → registered definition →
/// <see cref="IWorkflowHost"/> → completed instance) still functions end-to-end under the 1.6.0
/// override, not to exercise dynamic-LINQ's Inputs-parsing foot-gun (see the spike's
/// FINDINGS.md for that; Switchyard's own loader — Task 6+ — avoids it altogether).
/// </para>
///
/// <para>
/// In-memory persistence (workflow-core's default when <c>UseMongoDB</c> is not configured) is used
/// here per the brief — this is a DSL/dynamic-LINQ compatibility proof, not a persistence proof (see
/// <see cref="MongoSmokeTests"/> for the Mongo fixture proof).
/// </para>
/// </summary>
public class DslCompatTests
{
    private const string WorkflowId = "dsl-compat-workflow";

    private const string DefinitionJson = """
    {
      "Id": "dsl-compat-workflow",
      "Version": 1,
      "DataType": "Newtonsoft.Json.Linq.JObject, Newtonsoft.Json",
      "Steps": [
        {
          "Id": "Step1",
          "StepType": "Switchyard.Workflows.Tests.TrivialLeafStep, Switchyard.Workflows.Tests"
        }
      ]
    }
    """;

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

    [Fact]
    public async Task Dsl_runs_a_trivial_workflow_with_dynamic_core_1_6_0()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(options =>
        {
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });
        services.AddWorkflowDSL();

        var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IWorkflowHost>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loader = provider.GetRequiredService<IDefinitionLoader>();

        // Loads the JSON string into a WorkflowDefinition AND registers it with the host's
        // IWorkflowRegistry (LoadDefinition calls registry.RegisterWorkflow internally).
        loader.LoadDefinition(DefinitionJson, Deserializers.Json);

        host.Start();
        try
        {
            var seed = new JObject();
            var workflowId = await host.StartWorkflow(WorkflowId, seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);

            var data = instance.Data.Should().BeOfType<JObject>().Subject;
            data["Ran"]!.Value<bool>().Should().BeTrue();
        }
        finally
        {
            host.Stop();
        }
    }
}

/// <summary>
/// A single-leaf step body referenced by the DSL JSON definition above via assembly-qualified
/// <c>StepType</c> name. Must be public with a public parameterless constructor — the DSL's
/// <c>DefinitionLoader.ConvertSteps</c> resolves <c>StepType</c> via <c>Type.GetType(...)</c>. Sets a
/// flag on the workflow's JObject data so the test can assert the step actually ran, not just that
/// the workflow status flipped to Complete.
/// </summary>
public class TrivialLeafStep : StepBodyAsync
{
    public override Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        var data = (JObject)context.Workflow.Data;
        data["Ran"] = true;
        return Task.FromResult(ExecutionResult.Next());
    }
}
