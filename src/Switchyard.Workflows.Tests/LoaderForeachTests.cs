using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Schemas;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Tests for <see cref="SwitchyardDefinitionLoader"/>'s third step shape: a <c>foreach</c>
/// container. Proves the loader parses a JSON <c>foreach</c>/<c>do</c>/<c>runParallel</c> step into a
/// stock <see cref="WorkflowCore.Primitives.Foreach"/> <see cref="WorkflowStep{TStepBody}"/> whose
/// <c>Collection</c> is wired via the workflow's resolved <see cref="IPathBinder"/> reading the parent
/// document, with body steps built as normal <c>SchemaStep</c>s carrying
/// <c>BindsFromItem=true</c>/<c>OutputMode=Discarded</c> (Task 1) -- driven end-to-end (in-memory
/// persistence) for both sequential and parallel iteration, reusing Task 1's
/// <see cref="IItemSink"/>/<see cref="RecordItemStep"/> test harness rather than redefining it.
/// </summary>
public class LoaderForeachTests
{
    private const string ForeachJson = """
    {
      "id": "notify-each",
      "version": 1,
      "steps": [
        {
          "id": "loop",
          "stepType": "foreach",
          "foreach": "$.items",
          "runParallel": false,
          "do": [
            { "id": "record", "stepType": "RecordItemStep" }
          ]
        }
      ]
    }
    """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loads_foreach_from_json_binds_items_typed_and_leaves_data_unmutated(bool runParallel)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<RecordItemStep>();
        var provider = services.BuildServiceProvider();

        var loader = BuildLoader(provider, ("RecordItemStep", typeof(RecordItemStep)));
        var json = ForeachJson.Replace("\"runParallel\": false", $"\"runParallel\": {runParallel.ToString().ToLowerInvariant()}");
        var definition = loader.Load(json);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JObject
            {
                ["items"] = new JArray(new JObject { ["Name"] = "a" }, new JObject { ["Name"] = "b" }),
                ["untouched"] = "original",
            };
            var wfId = await host.StartWorkflow("notify-each", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Cast<ItemDto>().Select(d => d.Name).OrderBy(n => n).Should().Equal("a", "b");
            ((JObject)instance.Data)["untouched"]!.Value<string>().Should().Be("original");
        }
        finally
        {
            host.Stop();
        }
    }

    /// <summary>
    /// Reconciled against <c>LoaderLeafTests</c>/<c>LoaderBranchingTests</c>' established
    /// loader-construction pattern: <see cref="StepTypeRegistry"/> is constructed with its full
    /// name-to-Type map up front (no parameterless constructor / no <c>Register</c> method exists),
    /// and the <see cref="SwitchyardDefinitionLoader"/> constructor's arg order is
    /// (stepTypes, stepErrorPolicyStore, schemaProvider, binderRegistry, serviceProviderIsService).
    /// </summary>
    private static SwitchyardDefinitionLoader BuildLoader(
        IServiceProvider provider, params (string name, Type type)[] stepTypes)
    {
        var registry = new StepTypeRegistry(stepTypes.ToDictionary(t => t.name, t => t.type));
        return new SwitchyardDefinitionLoader(
            registry,
            new StepErrorPolicyStore(),
            new StepSchemaProvider(),
            new BinderRegistry(),
            provider.GetRequiredService<IServiceProviderIsService>());
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string id, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(id);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated) return instance;
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("never persisted");
    }
}
