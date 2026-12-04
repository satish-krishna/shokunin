using System;
using System.Collections.Generic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Load-time fail-fast validation for the <c>if</c> step shape (Task 2 of the while/if loader
/// ports): stepType must be the literal "if", an if step must not also declare
/// outcomes/outcomeFrom (container, not a branch point), if/do must be non-empty, each body step
/// must be leaf-only (no nested foreach/if/while, no outcomes/outcomeFrom), and body routing must
/// stay inside the container (<see cref="ContainerBodyRouting"/>, exercised here for the "if" kind
/// specifically).
/// </summary>
/// <remarks>
/// Note the deliberate ASYMMETRY with <c>LoaderForeachValidationTests</c>: unlike a foreach body,
/// an if/while body step is allowed to declare <c>outputPath</c> (it binds AND writes Data), so
/// there is no "Rejects_body_step_with_outputPath" analog here -- see
/// <see cref="Shokunin.Workflows.Loading.Shapes.IfStrategy"/>'s remarks.
/// <see cref="BuildLoader"/> mirrors <c>LoaderForeachValidationTests</c>/<c>LoaderForeachTests</c>'
/// established construction pattern.
/// </remarks>
public class LoaderIfValidationTests
{
    private static ShokuninDefinitionLoader BuildLoader()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        var provider = services.BuildServiceProvider();
        var registry = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["RecordIfBodyStep"] = typeof(RecordIfBodyStep),
            ["AfterIfStep"] = typeof(AfterIfStep),
        });
        return new ShokuninDefinitionLoader(
            registry, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            provider.GetRequiredService<IServiceProviderIsService>());
    }

    private static string Wrap(string step) =>
        $$"""{ "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [ {{step}} ] }""";

    [Fact]
    public void Rejects_if_with_non_if_stepType()
    {
        var json = Wrap("""{ "id": "gate", "stepType": "NotIf", "if": "run", "do": [ { "id": "b", "stepType": "RecordIfBodyStep" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*stepType*if*");
    }

    [Fact]
    public void Rejects_if_with_empty_expression()
    {
        var json = Wrap("""{ "id": "gate", "stepType": "if", "if": "", "do": [ { "id": "b", "stepType": "RecordIfBodyStep" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*if*expression*");
    }

    [Fact]
    public void Rejects_if_with_empty_do()
    {
        var json = Wrap("""{ "id": "gate", "stepType": "if", "if": "run", "do": [] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*empty*do*");
    }

    [Fact]
    public void Rejects_if_that_also_declares_outcomes()
    {
        var json = Wrap("""{ "id": "gate", "stepType": "if", "if": "run", "outcomes": { "a": "b" }, "do": [ { "id": "b", "stepType": "RecordIfBodyStep" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*if*outcomes*");
    }

    [Fact]
    public void Rejects_nested_container_in_body()
    {
        var json = Wrap("""{ "id": "gate", "stepType": "if", "if": "run", "do": [ { "id": "b", "stepType": "foreach", "foreach": "$.inner", "do": [ { "id": "c", "stepType": "RecordIfBodyStep" } ] } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*nested containers*");
    }

    [Fact]
    public void Rejects_body_step_with_outcomes()
    {
        var json = Wrap("""{ "id": "gate", "stepType": "if", "if": "run", "do": [ { "id": "b", "stepType": "RecordIfBodyStep", "outcomeFrom": "$.d", "outcomes": { "a": "b" } } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*leaf*");
    }

    // ------------------------------------------------------------------------------------------
    // Body routing must stay inside the if -- ContainerBodyRouting, exercised for the "if" kind.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Rejects_body_next_pointing_outside_its_do_list()
    {
        var json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            {
              "id": "gate", "stepType": "if", "if": "run",
              "do": [ { "id": "b", "stepType": "RecordIfBodyStep", "next": "after" } ]
            },
            { "id": "after", "stepType": "AfterIfStep" }
          ]
        }
        """;
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*'b'*next*'after'*same*do*");
    }

    [Fact]
    public void Rejects_top_level_next_targeting_a_body_step()
    {
        var json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "before", "stepType": "AfterIfStep", "next": "b" },
            {
              "id": "gate", "stepType": "if", "if": "run",
              "do": [ { "id": "b", "stepType": "RecordIfBodyStep" } ]
            }
          ]
        }
        """;
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'before'*next*'b'*if body step*");
    }
}
