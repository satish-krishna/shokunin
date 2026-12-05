using System.Collections.Generic;
using System.Text.Json.Nodes;
using FluentAssertions;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public sealed class ChildSummaryAndGuardTests
{
    private readonly TransitionResolver _resolver = new(new JmesPathBinder());

    [Fact]
    public void Empty_summary_populates_all_status_keys_with_zero()
    {
        var json = ChildSummary.Empty.ToJsonObject();

        json["total"]!.GetValue<int>().Should().Be(0);
        json["active"]!.GetValue<int>().Should().Be(0);

        var byStatus = json["byStatus"]!.AsObject();
        byStatus["inProgress"]!.GetValue<int>().Should().Be(0);
        byStatus["waitingOnHuman"]!.GetValue<int>().Should().Be(0);
        byStatus["completed"]!.GetValue<int>().Should().Be(0);
        byStatus["failed"]!.GetValue<int>().Should().Be(0);
        byStatus["timedOut"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public void FromBuckets_aggregates_totals_active_states_statuses_and_types()
    {
        var summary = ChildSummary.FromBuckets(
        [
            new ChildSummaryBucket("alpha", "running", EntityStatus.InProgress, 2),
            new ChildSummaryBucket("alpha", "done", EntityStatus.Completed, 3),
            new ChildSummaryBucket("beta", "open", EntityStatus.WaitingOnHuman, 1),
            new ChildSummaryBucket("beta", "errored", EntityStatus.Failed, 1),
        ]);

        summary.Total.Should().Be(7);
        summary.Active.Should().Be(3); // 2 InProgress + 1 WaitingOnHuman
        summary.ByState["running"].Should().Be(2);
        summary.ByState["done"].Should().Be(3);
        summary.ByState["open"].Should().Be(1);
        summary.ByState["errored"].Should().Be(1);
        summary.ByStatus["inProgress"].Should().Be(2);
        summary.ByStatus["waitingOnHuman"].Should().Be(1);
        summary.ByStatus["completed"].Should().Be(3);
        summary.ByStatus["failed"].Should().Be(1);
        summary.ByStatus["timedOut"].Should().Be(0);

        summary.ByType["alpha"].Total.Should().Be(5);
        summary.ByType["alpha"].Active.Should().Be(2);
        summary.ByType["beta"].Total.Should().Be(2);
        summary.ByType["beta"].Active.Should().Be(1);
    }

    [Fact]
    public void TransitionResolver_evaluates_children_guards_without_touching_entity_data()
    {
        var state = new StateDefinition
        {
            On = new Dictionary<string, IReadOnlyList<TransitionDefinition>>
            {
                ["child.changed"] =
                [
                    new TransitionDefinition { When = "children.byStatus.failed > `0`", To = "degraded" },
                    new TransitionDefinition { When = "children.byType.beta.active > `0`", To = "degraded" },
                    new TransitionDefinition { When = "children.active == `0` && children.total > `0`", To = "ready" },
                    new TransitionDefinition { When = "children.active > `0`", To = "working" },
                ],
            },
        };

        var data = new JsonObject { ["name"] = "parent" };

        // Active beta child -> degraded.
        var withBeta = ChildSummary.FromBuckets([new ChildSummaryBucket("beta", "open", EntityStatus.WaitingOnHuman, 1)]);
        _resolver.Resolve(state, "child.changed", data, withBeta)!.To.Should().Be("degraded");

        // Only active alpha child (no beta at all) -> working.
        var onlyAlpha = ChildSummary.FromBuckets([new ChildSummaryBucket("alpha", "running", EntityStatus.InProgress, 1)]);
        _resolver.Resolve(state, "child.changed", data, onlyAlpha)!.To.Should().Be("working");

        // All completed -> ready.
        var allDone = ChildSummary.FromBuckets([new ChildSummaryBucket("alpha", "done", EntityStatus.Completed, 2)]);
        _resolver.Resolve(state, "child.changed", data, allDone)!.To.Should().Be("ready");

        // No children at all -> no transition matches.
        _resolver.Resolve(state, "child.changed", data, ChildSummary.Empty).Should().BeNull();

        // Entity data remains completely untouched.
        data.Count.Should().Be(1);
        data["name"]!.GetValue<string>().Should().Be("parent");
    }

    [Fact]
    public void GuardPathScanner_ignores_children_references_when_validating_data_schema()
    {
        var json = """
        {
          "entityType": "parent-node",
          "version": 1,
          "dataSchema": {
            "type": "object",
            "properties": {
              "label": { "type": "string" }
            }
          },
          "initial": "idle",
          "states": {
            "idle": {
              "on": {
                "child.changed": [
                  { "when": "children.active > `0` && data.label == 'prod'", "to": "active" }
                ]
              }
            },
            "active": {}
          }
        }
        """;

        var loader = new StatechartLoader();
        var def = loader.Load(json);
        def.EntityType.Should().Be("parent-node");
    }
}
