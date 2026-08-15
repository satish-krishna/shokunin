using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Tests for the JSONPath/JMESPath <see cref="IPathBinder"/> implementations and the DI-injectable
/// <see cref="BinderRegistry"/> (Task 4: port binders + registry, production-clean). Pure
/// <see cref="JObject"/>/<see cref="JToken"/> operations -- no Mongo, no <c>WorkflowCore</c> host --
/// kept fast and in-memory.
///
/// <para>
/// Ported from
/// <c>D:\Repos\workflow-binding-spike\src\WorkflowBinding.Spike.Tests\BinderSelectionTests.cs</c>,
/// adapted: the spike exercised binders indirectly through <c>SchemaStep</c> (not ported until
/// Task 5 -- out of scope here), so these tests exercise <see cref="IPathBinder"/>/
/// <see cref="IBinderRegistry"/> directly instead.
/// </para>
///
/// <para>
/// The concurrency test below is the whole point of this task: the spike's <c>JmesPathBinder</c>
/// reused a parser instance field (not thread-safe); Switchyard's fixes that by constructing a
/// fresh JMESPath parser per <see cref="IPathBinder.Select"/> call. "Stateless by inspection" isn't
/// good enough -- the test runs ONE shared <c>JmesPathBinder</c> instance under real parallelism and
/// checks per-call correctness (not merely "no exception"), so state bleeding between concurrent
/// calls would surface as a wrong-result failure.
/// </para>
/// </summary>
public class BinderTests
{
    private static JObject MakeOrderData(int total) => new()
    {
        ["order"] = new JObject { ["total"] = total },
        ["items"] = new JArray
        {
            new JObject { ["price"] = 5 },
            new JObject { ["price"] = 6 },
            new JObject { ["price"] = 7 },
        },
    };

    #region JsonPathBinder

    [Fact]
    public void JsonPathBinder_with_null_expression_returns_whole_data()
    {
        var data = MakeOrderData(42);

        var result = new JsonPathBinder().Select(data, null);

        result.Should().BeSameAs(data);
    }

    [Fact]
    public void JsonPathBinder_with_empty_expression_returns_whole_data()
    {
        var data = MakeOrderData(42);

        var result = new JsonPathBinder().Select(data, string.Empty);

        result.Should().BeSameAs(data);
    }

    [Fact]
    public void JsonPathBinder_selects_nested_value()
    {
        var data = MakeOrderData(42);

        var result = new JsonPathBinder().Select(data, "$.order.total");

        result!.Value<int>().Should().Be(42);
    }

    [Fact]
    public void JsonPathBinder_with_no_match_returns_null()
    {
        var data = MakeOrderData(42);

        var result = new JsonPathBinder().Select(data, "$.nonexistent.path");

        result.Should().BeNull();
    }

    [Fact]
    public void JsonPathBinder_distinguishes_present_null_from_absent()
    {
        // JsonPathBinder (Newtonsoft SelectToken) CAN tell "field absent" apart from "field
        // present with JSON null value" -- unlike JmesPathBinder below. See
        // JmesPathBinder_collapses_present_null_to_absent for the contrasting collapse.
        var data = new JObject { ["value"] = JValue.CreateNull() };
        var binder = new JsonPathBinder();

        var present = binder.Select(data, "$.value");
        present.Should().NotBeNull();
        present!.Type.Should().Be(JTokenType.Null);

        var absent = binder.Select(data, "$.missing");
        absent.Should().BeNull();
    }

    #endregion

    #region JmesPathBinder

    [Fact]
    public void JmesPathBinder_with_null_expression_returns_whole_data()
    {
        var data = MakeOrderData(42);

        var result = new JmesPathBinder().Select(data, null);

        result.Should().BeSameAs(data);
    }

    [Fact]
    public void JmesPathBinder_with_empty_expression_returns_whole_data()
    {
        var data = MakeOrderData(42);

        var result = new JmesPathBinder().Select(data, string.Empty);

        result.Should().BeSameAs(data);
    }

    [Fact]
    public void JmesPathBinder_projection_selects_array_of_values()
    {
        var data = MakeOrderData(42);

        var result = new JmesPathBinder().Select(data, "items[*].price");

        var array = result.Should().BeOfType<JArray>().Subject;
        array.Select(t => t.Value<int>()).Should().Equal(5, 6, 7);
    }

    [Fact]
    public void JmesPathBinder_function_call_returns_scalar()
    {
        var data = MakeOrderData(42);

        var result = new JmesPathBinder().Select(data, "length(items)");

        result!.Value<int>().Should().Be(3);
    }

    [Fact]
    public void JmesPathBinder_with_no_match_returns_null()
    {
        var data = MakeOrderData(42);

        var result = new JmesPathBinder().Select(data, "nonexistent.path");

        result.Should().BeNull();
    }

    [Fact]
    public void JmesPathBinder_collapses_present_null_to_absent()
    {
        // Documented collapse (see JmesPathBinder.Select XML doc): JMESPath has no way to
        // distinguish "field absent" from "field present with JSON null value" -- both come back
        // as a real C# null from this binder, in contrast to JsonPathBinder above.
        var data = new JObject { ["value"] = JValue.CreateNull() };
        var binder = new JmesPathBinder();

        var present = binder.Select(data, "value");
        var absent = binder.Select(data, "missing");

        present.Should().BeNull();
        absent.Should().BeNull();
    }

    [Fact]
    public void JmesPathBinder_used_concurrently_from_many_tasks_produces_correct_results_with_no_corruption()
    {
        // THE POINT of this task. A single shared JmesPathBinder instance is hammered from many
        // parallel tasks. Every case checks a PER-CALL expected result (not just "no exception"),
        // so state bleeding between concurrent calls surfaces as a wrong-result failure.
        //
        // Case 3 below ("$.order.total" -- a root-context reference) is the discriminating case:
        // decompiling DevLab.JmesPath.Net confirms every expression parsed from the SAME JmesPath
        // instance shares that instance's single internal ScopeParticipant, whose root_ field is
        // overwritten on every Transform call. Reusing one JmesPath instance (the spike's old
        // pattern) across concurrent Select calls was empirically confirmed, while building this
        // binder, to corrupt case 3's result thousands of times per 10k concurrent calls -- one
        // thread's root data leaking into another's evaluation. Cases 1/2 (plain field access,
        // "length()") don't exercise that shared state at all and pass even under the buggy
        // shared-parser pattern, which is why case 3 is required to give this test teeth.
        var binder = new JmesPathBinder();
        const int iterations = 5000;

        var exceptions = new ConcurrentBag<Exception>();
        var failures = new ConcurrentBag<string>();

        Parallel.For(0, iterations, i =>
        {
            try
            {
                switch (i % 3)
                {
                    case 0:
                    {
                        var data = new JObject { ["order"] = new JObject { ["total"] = i } };
                        var result = binder.Select(data, "order.total");
                        if (result is null || result.Value<int>() != i)
                        {
                            failures.Add($"iter {i}: order.total expected {i}, got {result?.ToString() ?? "null"}");
                        }
                        break;
                    }
                    case 1:
                    {
                        var count = i % 10 + 1;
                        var data = new JObject
                        {
                            ["items"] = new JArray(Enumerable.Range(0, count).Select(n => (JToken)new JValue(n))),
                        };
                        var result = binder.Select(data, "length(items)");
                        if (result is null || result.Value<int>() != count)
                        {
                            failures.Add($"iter {i}: length(items) expected {count}, got {result?.ToString() ?? "null"}");
                        }
                        break;
                    }
                    default:
                    {
                        // Root-context reference ($) inside a projection: forces every call to
                        // mutate (and then read back) the shared root state a reused parser would
                        // race on. Distinct per-iteration values on BOTH items[].price and
                        // order.total let a leaked root be detected precisely.
                        var data = new JObject
                        {
                            ["order"] = new JObject { ["total"] = i },
                            ["items"] = new JArray(new JObject { ["price"] = i + 1 }),
                        };
                        var result = binder.Select(data, "items[*].{price: price, total: $.order.total}");
                        var array = result as JArray;
                        var entry = array?[0];
                        var price = entry?["price"]?.Value<int>();
                        var total = entry?["total"]?.Value<int>();
                        if (price != i + 1 || total != i)
                        {
                            failures.Add($"iter {i}: root-ref expected price={i + 1},total={i}, got price={price?.ToString() ?? "null"},total={total?.ToString() ?? "null"}");
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        exceptions.Should().BeEmpty();
        failures.Should().BeEmpty();
    }

    #endregion

    #region BinderRegistry

    [Fact]
    public void Registry_resolves_null_or_empty_language_to_jsonpath()
    {
        var registry = new BinderRegistry();

        registry.Resolve(null).Should().BeOfType<JsonPathBinder>();
        registry.Resolve(string.Empty).Should().BeOfType<JsonPathBinder>();
    }

    [Fact]
    public void Registry_resolve_is_case_insensitive()
    {
        var registry = new BinderRegistry();

        registry.Resolve("JSONPath").Should().BeOfType<JsonPathBinder>();
        registry.Resolve("JMESPATH").Should().BeOfType<JmesPathBinder>();
    }

    [Fact]
    public void Registry_resolve_of_unknown_language_throws_naming_it()
    {
        var registry = new BinderRegistry();

        var act = () => registry.Resolve("xpath");

        act.Should().Throw<InvalidOperationException>().WithMessage("*xpath*");
    }

    [Fact]
    public void Registry_has_no_linq_binder_by_default()
    {
        var registry = new BinderRegistry();

        var act = () => registry.Resolve("linq");

        act.Should().Throw<InvalidOperationException>().WithMessage("*linq*");
    }

    [Fact]
    public void Registry_is_extensible_without_modifying_the_class()
    {
        var registry = new BinderRegistry();
        registry.Register("stub", new StubBinder());

        registry.Resolve("stub").Should().BeOfType<StubBinder>();
    }

    [Fact]
    public void Registry_is_DI_constructible_with_additional_binders_up_front()
    {
        // Proves the registry is DI-injectable: constructed with its name->binder map (here via
        // the constructor's additionalBinders parameter, exactly how a DI composition root would
        // register it as a singleton), NOT resolved from a static-per-generic default.
        var registry = new BinderRegistry(new[]
        {
            new KeyValuePair<string, IPathBinder>("stub", new StubBinder()),
        });

        registry.Resolve("stub").Should().BeOfType<StubBinder>();
        registry.Resolve(null).Should().BeOfType<JsonPathBinder>();
    }

    private sealed class StubBinder : IPathBinder
    {
        public JToken? Select(JObject data, string? expression) => new JValue(777);
    }

    #endregion
}
