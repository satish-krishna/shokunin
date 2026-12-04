using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// A plain (whole-document-bound), side-effect-free leaf step -- the shared "noop" <c>stepType</c>
/// used across the timer-loader test suites (Delay/Schedule/Recur: Tasks 3/5/8) wherever a step's
/// own body is irrelevant to what is being proven (validation-only tests, or a filler sibling in a
/// linear chain). Mirrors <c>LoaderIfTests.RecordIfBodyStep</c>/<c>AfterIfStep</c>'s shape (a PLAIN
/// <see cref="SchemaStep{TIn,TOut}"/>, whole-document bind) but -- unlike those -- has NO constructor
/// dependency, so it needs no DI registration beyond <c>services.AddTransient&lt;NoopStep&gt;()</c>
/// (and is even parameterless-Activator-constructible with none at all, per
/// <c>StepValidation.ValidateStepConstructible</c>).
/// </summary>
public sealed class NoopStep : SchemaStep<JsonObject, Unit>, Shokunin.Workflows.Metadata.IStepMetadata
{
    public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("NoopStep", "Test step NoopStep.", "Test");

    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult(Unit.Value);
}

/// <summary>
/// Shared timer-strategy test harness (Delay/Schedule/Recur: Tasks 3/5/8) -- two build helpers, each
/// modeled on an EXISTING loader-test convention rather than a new one:
/// <list type="bullet">
/// <item><description>
/// <see cref="BuildLoader"/> mirrors <c>LoaderLeafTests</c>' hand-constructed-loader pattern (no DI
/// container beyond an empty-registration <see cref="IServiceProviderIsService"/>, no host) -- for
/// load/validation-only tests that never start a workflow.
/// </description></item>
/// <item><description>
/// <see cref="BuildInMemoryHost"/> mirrors <c>LoaderIfTests</c>' per-test in-memory (non-Mongo)
/// <c>services.AddWorkflow(...)</c> host construction -- for behavioral (run-to-completion) tests.
/// The caller supplies its own <see cref="ServiceCollection"/> (so it can register test-local
/// singletons like an <c>IItemSink</c> probe and marker step types BEFORE the provider is built,
/// exactly as <c>LoaderIfTests</c> does inline) plus any additional <c>stepType</c> name -&gt; body
/// <see cref="Type"/> pairs; "noop" -&gt; <see cref="NoopStep"/> is always registered.
/// </description></item>
/// </list>
/// Both wire "noop" -&gt; <see cref="NoopStep"/> so JSON fixtures across timer test files can share the
/// same trivial leaf/filler <c>stepType</c>.
/// </summary>
public static class TimerTestHarness
{
    /// <summary>
    /// Builds a <see cref="ShokuninDefinitionLoader"/> directly (no DI container beyond an
    /// empty-registration <see cref="IServiceProviderIsService"/>, no host) -- mirrors
    /// <c>LoaderLeafTests.NoRegistrationsServiceProviderIsService</c> plus its hand-constructed-loader
    /// calls. <see cref="NoopStep"/> has a public parameterless constructor, so the
    /// empty-registration <see cref="IServiceProviderIsService"/> still lets <c>Load()</c> succeed via
    /// the parameterless-constructible fallback (<c>StepValidation.ValidateStepConstructible</c>).
    /// </summary>
    public static ShokuninDefinitionLoader BuildLoader()
    {
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type> { ["noop"] = typeof(NoopStep) });
        var noRegistrations = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceProviderIsService>();

        return new ShokuninDefinitionLoader(
            stepTypes, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(), noRegistrations);
    }

    /// <summary>
    /// Finishes an in-memory (non-Mongo persistence), non-DI-registered-loader workflow host from a
    /// caller-supplied <paramref name="services"/> -- mirrors <c>LoaderIfTests</c>' per-test
    /// <c>services.AddWorkflow(...)</c> construction (100ms poll interval; default in-memory
    /// persistence/registry, since <c>UseMongoDB</c> is never called -- per this repo's rule, never
    /// call <c>ScopedWorkflowDataSerialization.EnsureRegistered()</c> on a non-Mongo host, and this
    /// helper does not). The caller registers its own test-local services (an <c>IItemSink</c> probe
    /// singleton, marker step transients, ...) on <paramref name="services"/> BEFORE calling this --
    /// exactly the order <c>LoaderIfTests</c> uses inline. "noop" -&gt; <see cref="NoopStep"/> is always
    /// added; <paramref name="additionalStepTypes"/> supplies any other <c>stepType</c> name -&gt; body
    /// <see cref="Type"/> pairs (each auto-registered <c>AddTransient</c>, so the caller does not have
    /// to do that separately).
    /// </summary>
    public static (ServiceProvider Provider, ShokuninDefinitionLoader Loader) BuildInMemoryHost(
        ServiceCollection services, params (string Name, Type Type)[] additionalStepTypes)
    {
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        services.AddTransient<NoopStep>();

        var map = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase) { ["noop"] = typeof(NoopStep) };
        foreach (var (name, type) in additionalStepTypes)
        {
            map[name] = type;
            services.AddTransient(type);
        }

        var provider = services.BuildServiceProvider();
        var stepTypes = new StepTypeRegistry(map);

        // Hand-constructed, like LoaderIfTests.BuildLoader -- not DI-resolved -- so the
        // IServiceProviderIsService it closes over is the SAME provider the additional step types
        // above were just registered against.
        var loader = new ShokuninDefinitionLoader(
            stepTypes, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            provider.GetRequiredService<IServiceProviderIsService>());

        return (provider, loader);
    }
}
