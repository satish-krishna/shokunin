using System;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Workflows.Tests;

public class ParallelRoutingTests
{
    private static ShokuninDefinitionLoader BuildLoader()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        var provider = services.BuildServiceProvider();
        var registry = new StepTypeRegistry(new System.Collections.Generic.Dictionary<string, Type>());
        return new ShokuninDefinitionLoader(
            registry, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            provider.GetRequiredService<IServiceProviderIsService>());
    }

    [Fact]
    public void Rejects_branch_step_routing_out_of_its_branch()
    {
        // branch A's step 'a1' declares next 'b1', a step in branch B -> escape.
        var json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "par", "stepType": "parallel", "branches": [
              [ { "id": "a1", "stepType": "x", "next": "b1" } ],
              [ { "id": "b1", "stepType": "x" } ] ] }
        ] }
        """;
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*a1*next*b1*branch*");
    }

    [Fact]
    public void Rejects_outside_step_routing_into_a_branch()
    {
        var json = """
        { "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [
          { "id": "before", "stepType": "x", "next": "a1" },
          { "id": "par", "stepType": "parallel", "branches": [ [ { "id": "a1", "stepType": "x" } ] ] }
        ] }
        """;
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*before*a1*parallel branch*");
    }
}
