using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// THE RISK GATE (spec §9.2 / v1-loader plan Task 2): proves that a <see cref="WorkflowDefinition"/>
/// can be hand-built entirely in code — no <c>WorkflowCore.DSL</c>, no <c>IWorkflowBuilder</c> fluent
/// API — and that workflow-core's NATIVE <c>WorkflowStep.Outcomes</c> branching mechanism routes an
/// instance to the correct next step based on the <c>ExecutionResult.OutcomeValue</c> a step returns.
///
/// <para>
/// This is the entire premise of Switchyard's custom JSON loader (Task 6/7): the loader will
/// construct <see cref="WorkflowDefinition"/> objects programmatically from parsed JSON and rely on
/// this exact mechanism for branch routing, rather than re-implementing branching itself. If this
/// wall existed, the whole custom-loader approach would be in question — hence proving it here, with
/// the absolute minimum scaffolding, before anything else is built on top of it.
/// </para>
///
/// <para>
/// The exact 3.14.0 API discovered by decompiling the installed <c>WorkflowCore.dll</c>
/// (ilspycmd, package version 3.14.0, netstandard2.0 lib) is documented in
/// <c>.superpowers/sdd/v1-loader/task-2-report.md</c>. Summary:
/// </para>
/// <list type="bullet">
/// <item><description>
/// Step construction: <c>WorkflowStep&lt;TStepBody&gt;</c> (concrete, public, parameterless-
/// constructible, in <c>WorkflowCore.Models</c>) is the concrete type behind the abstract
/// <c>WorkflowStep</c> base that <c>WorkflowDefinition.Steps</c> (a <c>WorkflowStepCollection</c>,
/// keyed by the step's integer <c>Id</c>) holds. Its <c>BodyType</c> override is <c>typeof(TStepBody)</c>.
/// </description></item>
/// <item><description>
/// <c>IStepOutcome</c> shape: concrete type is <c>WorkflowCore.Models.ValueOutcome</c>. It exposes a
/// write-only <c>LambdaExpression Value</c> (compiled and invoked against <c>workflow.Data</c> at
/// match time via <c>GetValue(data)</c>), an <c>int NextStep</c> (the target step's integer
/// <c>Id</c> — this is what <c>ExecutionPointerFactory.BuildNextPointer</c> actually reads to build
/// the next <c>ExecutionPointer</c>), a <c>string ExternalNextStepId</c> (informational only at
/// runtime — NOT resolved by the executor; only loaders/builders that translate string IDs to int IDs
/// at build time use it), and <c>Label</c>. <c>ValueOutcome.Matches(ExecutionResult, data)</c> compares
/// <c>GetValue(data)</c> to <c>executionResult.OutcomeValue</c> via <c>object.Equals</c>. A "constant
/// match-value delegate" is simply <c>(Expression&lt;Func&lt;object,object&gt;&gt;)(_ =&gt; "approve")</c> —
/// the lambda ignores its input and returns a constant.
/// </description></item>
/// <item><description>
/// Registration: <c>IWorkflowRegistry.RegisterWorkflow(WorkflowDefinition definition)</c> — a plain
/// public method, resolvable from the DI container built by <c>services.AddWorkflow(...)</c>. No DSL,
/// no fluent builder involved. <c>host.StartWorkflow(definitionId, data)</c> finds it via
/// <c>IWorkflowRegistry.GetDefinition</c> exactly as it would a DSL- or fluent-registered definition.
/// </description></item>
/// <item><description>
/// The first step to execute MUST have <c>Id == 0</c> — <c>ExecutionPointerFactory.BuildGenesisPointer</c>
/// hardcodes <c>StepId = 0</c> for the workflow's starting pointer.
/// </description></item>
/// </list>
public class ProgrammaticBranchingTests
{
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

    /// <summary>
    /// Hand-builds a 3-step <see cref="WorkflowDefinition"/> in code: a <c>Decider</c> step (Id 0)
    /// whose <c>Outcomes</c> are two constant-delegate <see cref="ValueOutcome"/>s routing to either
    /// <c>MarkApprove</c> (Id 1) or <c>MarkReject</c> (Id 2), built with NO fluent builder and NO DSL.
    /// Registers it directly via <see cref="IWorkflowRegistry.RegisterWorkflow(WorkflowDefinition)"/>
    /// and asserts workflow-core's native outcome-matching routes to the correct branch — for BOTH
    /// the "approve" and "reject" decisions — leaving the other branch's step un-run.
    /// </summary>
    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task Hand_built_definition_with_outcomes_routes_natively(string decision)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(options =>
        {
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });

        var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var definitionId = $"programmatic-branching-{decision}";
        registry.RegisterWorkflow(BuildDefinition(definitionId));

        host.Start();
        try
        {
            var probe = new BranchProbe { Decision = decision };
            var workflowId = await host.StartWorkflow(definitionId, probe);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);

            var data = instance.Data.Should().BeOfType<BranchProbe>().Subject;
            if (decision == "approve")
            {
                data.ApproveRan.Should().BeTrue();
                data.RejectRan.Should().BeFalse();
            }
            else
            {
                data.RejectRan.Should().BeTrue();
                data.ApproveRan.Should().BeFalse();
            }
        }
        finally
        {
            host.Stop();
        }
    }

    /// <summary>
    /// Builds the definition entirely via public workflow-core model types — no
    /// <c>IWorkflowBuilder</c>, no JSON, no <see cref="WorkflowCore.DSL"/>.
    /// </summary>
    private static WorkflowDefinition BuildDefinition(string id)
    {
        var definition = new WorkflowDefinition
        {
            Id = id,
            Version = 1,
            DataType = typeof(BranchProbe),
        };

        var decider = new WorkflowStep<DeciderStep>
        {
            Id = 0,
            Name = "Decider",
            ExternalId = "Decider",
            Outcomes = new List<IStepOutcome>
            {
                new ValueOutcome
                {
                    Value = (Expression<Func<object, object>>)(_ => "approve"),
                    NextStep = 1,
                    ExternalNextStepId = "MarkApprove",
                    Label = "approve",
                },
                new ValueOutcome
                {
                    Value = (Expression<Func<object, object>>)(_ => "reject"),
                    NextStep = 2,
                    ExternalNextStepId = "MarkReject",
                    Label = "reject",
                },
            },
        };

        var markApprove = new WorkflowStep<MarkApproveStep>
        {
            Id = 1,
            Name = "MarkApprove",
            ExternalId = "MarkApprove",
        };

        var markReject = new WorkflowStep<MarkRejectStep>
        {
            Id = 2,
            Name = "MarkReject",
            ExternalId = "MarkReject",
        };

        definition.Steps.Add(decider);
        definition.Steps.Add(markApprove);
        definition.Steps.Add(markReject);

        return definition;
    }
}

/// <summary>
/// The workflow's data object. Doubles as the "probe" — steps record what ran by mutating it
/// directly, mirroring the pattern <see cref="DslCompatTests.TrivialLeafStep"/> uses with a JObject.
/// Must be a reference type with a public parameterless constructor per <c>IWorkflowHost.StartWorkflow&lt;TData&gt;</c>'s
/// <c>where TData : class, new()</c> constraint.
/// </summary>
public class BranchProbe
{
    public string Decision { get; set; } = "approve";

    public bool ApproveRan { get; set; }

    public bool RejectRan { get; set; }
}

/// <summary>
/// Returns <c>ExecutionResult.Outcome(data.Decision)</c> — the constant string set on the probe
/// before the workflow starts. This is the step whose native <c>Outcomes</c> routing is under test.
/// </summary>
public class DeciderStep : StepBodyAsync
{
    public override Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        var data = (BranchProbe)context.Workflow.Data;
        return Task.FromResult(ExecutionResult.Outcome(data.Decision));
    }
}

public class MarkApproveStep : StepBodyAsync
{
    public override Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        var data = (BranchProbe)context.Workflow.Data;
        data.ApproveRan = true;
        return Task.FromResult(ExecutionResult.Next());
    }
}

public class MarkRejectStep : StepBodyAsync
{
    public override Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        var data = (BranchProbe)context.Workflow.Data;
        data.RejectRan = true;
        return Task.FromResult(ExecutionResult.Next());
    }
}
