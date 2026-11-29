using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class FeatureLifecycleTests
{
    // Scripted activities: build fails once, then succeeds; test passes; deploy succeeds.
    private sealed class ScriptedActivities : IActivityInvoker
    {
        private int _builds;
        public IReadOnlyList<StateEvent> Invoke(string activityId, EntityInstance entity) => activityId switch
        {
            "build-wf"  => new[] { ++_builds == 1 ? new StateEvent("build.failed") : new StateEvent("build.succeeded") },
            "test-wf"   => new[] { new StateEvent("test.passed") },
            "deploy-wf" => new[] { new StateEvent("deploy.succeeded") },
            _ => Array.Empty<StateEvent>()
        };
    }

    [Fact]
    public void High_risk_feature_walks_plan_build_retry_test_deploy_done()
    {
        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var def = new StatechartLoader().Load(json);
        var store = new InMemoryEntityStore();
        var rt = new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new ScriptedActivities(), () => DateTimeOffset.UnixEpoch);

        // Create: sits in 'plan' (no activity) waiting on human PRD approval.
        rt.Create("f1", new JsonObject { ["title"] = "SSO login", ["riskLevel"] = "high" });
        store.Load("f1")!.State.Should().Be("plan");
        store.Load("f1")!.Status.Should().Be(EntityStatus.WaitingOnHuman);

        // Human approves the PRD -> build launches, fails once (loops), succeeds, high-risk routes to test,
        // test passes -> deploy -> deploy succeeds -> done. All driven by the scripted activities.
        rt.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));

        var e = store.Load("f1")!;
        e.State.Should().Be("done");
        e.Status.Should().Be(EntityStatus.Completed);

        // The transition log is the audit trail: prove the retry loop and the guarded high->test hop happened.
        var hops = store.Log("f1").Select(r => $"{r.From}-{r.Event}->{r.To}").ToArray();
        hops.Should().ContainInOrder(
            "plan-prd.approved->build",
            "build-build.failed->build",
            "build-build.succeeded->test",
            "test-test.passed->deploy",
            "deploy-deploy.succeeded->done");
    }

    [Fact]
    public void Creating_with_data_that_violates_the_schema_is_rejected()
    {
        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var def = new StatechartLoader().Load(json);
        var rt = new StatechartRuntime(def, new InMemoryEntityStore(), new BinderRegistry().Resolve("jmespath"),
            new ScriptedActivities(), () => DateTimeOffset.UnixEpoch);

        var act = () => rt.Create("bad", new JsonObject { ["title"] = "x", ["riskLevel"] = "critical" }); // not in enum
        act.Should().Throw<DataValidationException>();
    }
}
