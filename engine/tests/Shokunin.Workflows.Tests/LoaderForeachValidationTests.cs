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
/// Load-time fail-fast validation for the <c>foreach</c> step shape (Task 3):
/// stepType must be the literal "foreach", a foreach step must not also declare
/// outcomes/outcomeFrom (container, not a branch point), foreach/do must be
/// non-empty, and each body step must be leaf-only (no nested foreach, no
/// outcomes/outcomeFrom, no outputPath -- reserved for a future write-back
/// feature).
/// </summary>
/// <remarks>
/// <see cref="BuildLoader"/> is reconciled against <c>LoaderForeachTests</c>/
/// <c>LoaderLeafTests</c>/<c>LoaderBranchingTests</c>' established construction
/// pattern: the real <see cref="StepTypeRegistry"/> has no parameterless
/// constructor and no <c>Register</c> method -- it takes its full
/// name-to-Type map up front via a <see cref="Dictionary{TKey,TValue}"/>
/// constructor argument.
/// </remarks>
public class LoaderForeachValidationTests
{
    private static ShokuninDefinitionLoader BuildLoader()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        var provider = services.BuildServiceProvider();
        var registry = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["RecordItemStep"] = typeof(RecordItemStep),
        });
        return new ShokuninDefinitionLoader(
            registry, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            provider.GetRequiredService<IServiceProviderIsService>());
    }

    private static string Wrap(string step) =>
        $$"""{ "id": "wf", "version": 1, "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" }, "steps": [ {{step}} ] }""";

    [Fact]
    public void Rejects_foreach_with_empty_do()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "$.items", "do": [] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*empty*do*");
    }

    [Fact]
    public void Rejects_foreach_with_non_foreach_stepType()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "NotForeach", "foreach": "$.items", "do": [ { "id": "b", "stepType": "RecordItemStep" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*stepType*foreach*");
    }

    [Fact]
    public void Rejects_foreach_with_empty_expression()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "", "do": [ { "id": "b", "stepType": "RecordItemStep" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*foreach*expression*");
    }

    [Fact]
    public void Rejects_foreach_that_also_declares_outcomes()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "$.items", "outcomes": { "a": "b" }, "do": [ { "id": "b", "stepType": "RecordItemStep" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*foreach*outcomes*");
    }

    [Fact]
    public void Rejects_body_step_with_outputPath()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "$.items", "do": [ { "id": "b", "stepType": "RecordItemStep", "outputPath": "$.x" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*outputPath*");
    }

    [Fact]
    public void Rejects_body_step_with_outcomes()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "$.items", "do": [ { "id": "b", "stepType": "RecordItemStep", "outcomeFrom": "$.d", "outcomes": { "a": "b" } } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*leaf*");
    }

    [Fact]
    public void Rejects_nested_foreach_in_body()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "$.items", "do": [ { "id": "b", "stepType": "foreach", "foreach": "$.inner", "do": [ { "id": "c", "stepType": "RecordItemStep" } ] } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*nested foreach*");
    }

    // ------------------------------------------------------------------------------------------
    // Fix 2 (whole-branch review): body routing must stay inside the loop. A body step's `next`
    // must name another step within the SAME `do` list, and no non-foreach-body routing target
    // (top-level `next`/`outcomes`/`default`) may resolve to a body step id -- either direction is
    // a pointer escaping/entering the Foreach child scope, which is undefined at runtime.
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
              "id": "loop", "stepType": "foreach", "foreach": "$.items",
              "do": [ { "id": "b", "stepType": "RecordItemStep", "next": "after" } ]
            },
            { "id": "after", "stepType": "RecordItemStep" }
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
            { "id": "before", "stepType": "RecordItemStep", "next": "b" },
            {
              "id": "loop", "stepType": "foreach", "foreach": "$.items",
              "do": [ { "id": "b", "stepType": "RecordItemStep" } ]
            }
          ]
        }
        """;
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'before'*next*'b'*body step*");
    }

    [Fact]
    public void Rejects_top_level_outcome_targeting_a_body_step()
    {
        var json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            {
              "id": "before", "stepType": "RecordItemStep", "outcomeFrom": "$.x",
              "outcomes": { "a": "b" }, "default": "loop"
            },
            {
              "id": "loop", "stepType": "foreach", "foreach": "$.items",
              "do": [ { "id": "b", "stepType": "RecordItemStep" } ]
            }
          ]
        }
        """;
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'before'*outcome*'a'*'b'*body step*");
    }

    // ------------------------------------------------------------------------------------------
    // compensateWith fix: onError.compensateWith is a fourth routing vector, structurally
    // identical to next/outcomes/default -- it must also stay inside the loop body boundary, in
    // both directions.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Rejects_body_compensateWith_pointing_outside_its_do_list()
    {
        var json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            {
              "id": "loop", "stepType": "foreach", "foreach": "$.items",
              "do": [ { "id": "b", "stepType": "RecordItemStep", "onError": { "behavior": "compensate", "compensateWith": "after" } } ]
            },
            { "id": "after", "stepType": "RecordItemStep" }
          ]
        }
        """;
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*'b'*compensateWith*'after'*same*do*");
    }

    [Fact]
    public void Rejects_top_level_compensateWith_targeting_a_body_step()
    {
        var json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "before", "stepType": "RecordItemStep", "onError": { "behavior": "compensate", "compensateWith": "b" } },
            {
              "id": "loop", "stepType": "foreach", "foreach": "$.items",
              "do": [ { "id": "b", "stepType": "RecordItemStep" } ]
            }
          ]
        }
        """;
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'before'*compensateWith*'b'*body step*");
    }
}
