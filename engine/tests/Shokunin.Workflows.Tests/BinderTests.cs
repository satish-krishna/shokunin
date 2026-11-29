using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Tests for the JSONPath/JMESPath <see cref="IPathBinder"/> implementations and the DI-injectable
/// <see cref="BinderRegistry"/>.
/// </summary>
public class BinderTests
{
    private static JsonObject MakeOrderData(int total) => new()
    {
        ["order"] = new JsonObject { ["total"] = total },
        ["items"] = new JsonArray
        {
            new JsonObject { ["price"] = 5 },
            new JsonObject { ["price"] = 6 },
            new JsonObject { ["price"] = 7 },
        },
    };

    #region JsonPathBinder

    [Fact]
    public void JsonPathBinder_with_null_expression_returns_whole_data()
    {
        var data = MakeOrderData(42);

        var result = new JsonPathBinder().Select(data, null);

        result.Found.Should().BeTrue();
        result.Value.Should().BeSameAs(data);
    }

    [Fact]
    public void JsonPathBinder_with_empty_expression_returns_whole_data()
    {
        var data = MakeOrderData(42);

        var result = new JsonPathBinder().Select(data, string.Empty);

        result.Found.Should().BeTrue();
        result.Value.Should().BeSameAs(data);
    }

    [Fact]
    public void JsonPathBinder_selects_nested_value()
    {
        var data = MakeOrderData(42);

        var result = new JsonPathBinder().Select(data, "$.order.total");

        result.Found.Should().BeTrue();
        result.Value!.GetValue<int>().Should().Be(42);
    }

    [Fact]
    public void JsonPathBinder_with_no_match_returns_missing()
    {
        var data = MakeOrderData(42);

        var result = new JsonPathBinder().Select(data, "$.nonexistent.path");

        result.Found.Should().BeFalse();
        result.Value.Should().BeNull();
    }

    [Fact]
    public void JsonPathBinder_distinguishes_present_null_from_absent()
    {
        var data = new JsonObject { ["value"] = null };
        var binder = new JsonPathBinder();

        var present = binder.Select(data, "$.value");
        present.Found.Should().BeTrue();
        present.Value.Should().BeNull();

        var absent = binder.Select(data, "$.missing");
        absent.Found.Should().BeFalse();
        absent.Value.Should().BeNull();
    }

    #endregion

    #region JmesPathBinder

    [Fact]
    public void JmesPathBinder_with_null_expression_returns_whole_data()
    {
        var data = MakeOrderData(42);

        var result = new JmesPathBinder().Select(data, null);

        result.Found.Should().BeTrue();
        result.Value.Should().BeSameAs(data);
    }

    [Fact]
    public void JmesPathBinder_with_empty_expression_returns_whole_data()
    {
        var data = MakeOrderData(42);

        var result = new JmesPathBinder().Select(data, string.Empty);

        result.Found.Should().BeTrue();
        result.Value.Should().BeSameAs(data);
    }

    [Fact]
    public void JmesPathBinder_projection_selects_array_of_values()
    {
        var data = MakeOrderData(42);

        var result = new JmesPathBinder().Select(data, "items[*].price");

        result.Found.Should().BeTrue();
        var array = result.Value.Should().BeOfType<JsonArray>().Subject;
        array.Select(t => t!.GetValue<int>()).Should().Equal(5, 6, 7);
    }

    [Fact]
    public void JmesPathBinder_function_call_returns_scalar()
    {
        var data = MakeOrderData(42);

        var result = new JmesPathBinder().Select(data, "length(items)");

        result.Found.Should().BeTrue();
        result.Value!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public void JmesPathBinder_with_no_match_returns_missing()
    {
        var data = MakeOrderData(42);

        var result = new JmesPathBinder().Select(data, "nonexistent.path");

        result.Found.Should().BeFalse();
        result.Value.Should().BeNull();
    }

    [Fact]
    public void JmesPathBinder_collapses_present_null_to_absent()
    {
        var data = new JsonObject { ["value"] = null };
        var binder = new JmesPathBinder();

        var present = binder.Select(data, "value");
        var absent = binder.Select(data, "missing");

        present.Found.Should().BeFalse();
        present.Value.Should().BeNull();
        absent.Found.Should().BeFalse();
        absent.Value.Should().BeNull();
    }

    [Fact]
    public void JmesPathBinder_used_concurrently_from_many_tasks_produces_correct_results_with_no_corruption()
    {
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
                        var data = new JsonObject { ["order"] = new JsonObject { ["total"] = i } };
                        var result = binder.Select(data, "order.total");
                        if (!result.Found || result.Value is null || result.Value.GetValue<int>() != i)
                        {
                            failures.Add($"iter {i}: order.total expected {i}, got {result.Value?.ToJsonString() ?? "null"}");
                        }
                        break;
                    }
                    case 1:
                    {
                        var count = i % 10 + 1;
                        var data = new JsonObject
                        {
                            ["items"] = new JsonArray(Enumerable.Range(0, count).Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
                        };
                        var result = binder.Select(data, "length(items)");
                        if (!result.Found || result.Value is null || result.Value.GetValue<int>() != count)
                        {
                            failures.Add($"iter {i}: length(items) expected {count}, got {result.Value?.ToJsonString() ?? "null"}");
                        }
                        break;
                    }
                    default:
                    {
                        var data = new JsonObject
                        {
                            ["order"] = new JsonObject { ["total"] = i },
                            ["items"] = new JsonArray(new JsonObject { ["price"] = i + 1, ["tag"] = $"t{i}" }),
                        };
                        var result = binder.Select(data, "items[*].{price: price, tag: tag}");
                        var array = result.Value as JsonArray;
                        var entry = array?[0];
                        var price = entry?["price"]?.GetValue<int>();
                        var tag = entry?["tag"]?.GetValue<string>();
                        if (price != i + 1 || tag != $"t{i}")
                        {
                            failures.Add($"iter {i}: projection expected price={i + 1},tag=t{i}, got price={price?.ToString() ?? "null"},tag={tag ?? "null"}");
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
        var registry = new BinderRegistry(new[]
        {
            new KeyValuePair<string, IPathBinder>("stub", new StubBinder()),
        });

        registry.Resolve("stub").Should().BeOfType<StubBinder>();
        registry.Resolve(null).Should().BeOfType<JsonPathBinder>();
    }

    private sealed class StubBinder : IPathBinder
    {
        public PathSelection Select(JsonObject data, string? expression) => PathSelection.Match(JsonValue.Create(777));
    }

    #endregion
}
