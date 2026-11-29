using System.Threading.Tasks;
using Flurl.Http;
using Flurl.Http.Testing;
using FluentAssertions;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Http;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Http.Tests;

/// <summary>
/// Unit tests for <see cref="HttpCallStep"/>, driven directly against <c>RunAsync</c> (mirroring
/// <c>SchemaStepTests</c>'s hand-built <see cref="StepExecutionContext"/> pattern -- no host, no
/// loader needed). Uses Flurl's ambient <see cref="HttpTest"/> to intercept the call; safe here
/// because the step runs on this test's own thread (HttpTest's interception is AsyncLocal-scoped
/// to the thread/async-flow that creates it) -- NOT a pattern to reuse for anything routed through
/// a real workflow-core host (a later task's concern).
/// </summary>
public class HttpCallStepTests
{
    [Fact]
    public async Task Http_call_writes_status_and_parsed_body()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("{\"status\":\"ready\"}", 200);

        var step = new HttpCallStep(new FlurlClient())
        {
            Binder = new JsonPathBinder(),
            InputPath = "$.request",
            OutputPath = "$.response",
        };

        var data = new JsonObject
        {
            ["request"] = new JsonObject
            {
                ["url"] = "http://bonsai.test/assess",
                ["method"] = "GET",
            },
        };

        var ctx = new StepExecutionContext
        {
            Workflow = new WorkflowInstance { Data = data },
        };

        await step.RunAsync(ctx);

        data["response"]!["status"]!.GetValue<int>().Should().Be(200);
        data["response"]!["body"]!["status"]!.GetValue<string>().Should().Be("ready");
    }

    [Fact]
    public async Task Http_call_surfaces_a_non_2xx_status_as_data_instead_of_throwing()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("{\"error\":\"not found\"}", 404);

        var step = new HttpCallStep(new FlurlClient())
        {
            Binder = new JsonPathBinder(),
            InputPath = "$.request",
            OutputPath = "$.response",
        };

        var data = new JsonObject
        {
            ["request"] = new JsonObject
            {
                ["url"] = "http://bonsai.test/missing",
                ["method"] = "GET",
            },
        };

        var ctx = new StepExecutionContext
        {
            Workflow = new WorkflowInstance { Data = data },
        };

        var act = () => step.RunAsync(ctx);

        await act.Should().NotThrowAsync();
        data["response"]!["status"]!.GetValue<int>().Should().Be(404);
        data["response"]!["body"]!["error"]!.GetValue<string>().Should().Be("not found");
    }

    [Fact]
    public async Task Http_call_sends_the_request_body_and_headers()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("{\"ok\":true}", 201);

        var step = new HttpCallStep(new FlurlClient())
        {
            Binder = new JsonPathBinder(),
            InputPath = "$.request",
            OutputPath = "$.response",
        };

        var data = new JsonObject
        {
            ["request"] = new JsonObject
            {
                ["url"] = "http://bonsai.test/submit",
                ["method"] = "POST",
                ["body"] = new JsonObject { ["name"] = "bonsai" },
                ["headers"] = new JsonObject { ["X-Test-Header"] = "abc" },
            },
        };

        var ctx = new StepExecutionContext
        {
            Workflow = new WorkflowInstance { Data = data },
        };

        await step.RunAsync(ctx);

        data["response"]!["status"]!.GetValue<int>().Should().Be(201);
        httpTest.ShouldHaveCalled("http://bonsai.test/submit")
            .WithVerb(System.Net.Http.HttpMethod.Post)
            .WithHeader("X-Test-Header", "abc")
            .WithRequestBody("{\"name\":\"bonsai\"}");
    }
}
