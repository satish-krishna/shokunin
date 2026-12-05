using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shokunin.Modules.Definitions;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Discovery;
using Shokunin.Modules.Discovery.Domain;
using Shokunin.Modules.Entities;
using Shokunin.Modules.Workflows;
using Shokunin.Persistence.Abstractions;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Metadata;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Hosting;

/// <summary>
/// Default implementation of <see cref="IShokuninBuilder"/> shared by headless and ASP.NET Core hosts.
/// </summary>
public class ShokuninBuilder : IShokuninBuilder
{
    private readonly Dictionary<string, StepRegistration> _stepRegistrations = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CodeWorkflowRegistration> _codeWorkflows = [];
    private readonly List<IModule> _extraModules = [];

    public ShokuninBuilder(IServiceCollection services, IConfiguration configuration)
    {
        Services = services ?? throw new ArgumentNullException(nameof(services));
        Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    public IServiceCollection Services { get; }

    public IConfiguration Configuration { get; }

    public ShokuninRuntimeOptions RuntimeOptions { get; } = new();

    public IShokuninBuilder AddStep<TStep>(string logicalName)
        where TStep : class, IStepBody, IStepMetadata =>
        AddStep(logicalName, typeof(TStep), TStep.Metadata);

    public IShokuninBuilder AddStep<TStep>(string logicalName, StepMetadata metadata)
        where TStep : class, IStepBody
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return AddStep(logicalName, typeof(TStep), metadata);
    }

    public IShokuninBuilder AddStep(string logicalName, Type stepType, StepMetadata? metadata = null)
    {
        if (string.IsNullOrWhiteSpace(logicalName))
        {
            throw new ArgumentException("Step logical name is required.", nameof(logicalName));
        }

        if (BuiltInStepShapeCatalog.Default.IsReservedShapeKey(logicalName))
        {
            throw new ArgumentException(
                $"Step logical name '{logicalName}' collides with a reserved built-in workflow step shape.",
                nameof(logicalName));
        }

        ArgumentNullException.ThrowIfNull(stepType);
        if (!typeof(IStepBody).IsAssignableFrom(stepType) || stepType.IsAbstract || stepType.IsInterface)
        {
            throw new ArgumentException(
                $"Step type '{stepType.FullName}' must be a concrete type implementing {nameof(IStepBody)}.",
                nameof(stepType));
        }

        var resolvedMetadata = metadata ?? StepMetadataResolver.ResolveRequired(stepType, logicalName);
        StepMetadataValidator.Validate(resolvedMetadata, logicalName);

        _stepRegistrations[logicalName] = new StepRegistration(
            logicalName,
            stepType,
            resolvedMetadata,
            StepMetadataResolver.IsSchemaStepType(stepType));
        Services.TryAddTransient(stepType);
        return this;
    }

    public IShokuninBuilder AddWorkflow(
        WorkflowDefinition definition,
        WorkflowMetadata metadata,
        string? inputLanguage = null,
        IReadOnlyList<string>? referencedStepTypes = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.Id))
        {
            throw new ArgumentException("Workflow definition id is required.", nameof(definition));
        }

        WorkflowMetadataValidator.Validate(metadata, definition.Id);
        _codeWorkflows.Add(new CodeWorkflowRegistration(definition, metadata, inputLanguage, referencedStepTypes));
        return this;
    }

    public IShokuninBuilder AddModule<TModule>() where TModule : class, IModule, new() =>
        AddModule(new TModule());

    public IShokuninBuilder AddModule(IModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        _extraModules.Add(module);
        return this;
    }

    public IShokuninBuilder ConfigureRuntime(Action<ShokuninRuntimeOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(RuntimeOptions);
        return this;
    }

    public IShokuninBuilder RegisterAuthProvider(ShokuninAuthKind kind, string providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName))
        {
            throw new ArgumentException("Auth provider name is required.", nameof(providerName));
        }

        var existing = Services
            .Where(d => d.ServiceType == typeof(ShokuninAuthRegistration))
            .Select(d => d.ImplementationInstance as ShokuninAuthRegistration)
            .Where(r => r is not null)
            .ToList();

        if (existing.Count > 0)
        {
            var names = string.Join(", ", existing.Select(e => e!.ProviderName));
            throw new InvalidOperationException(
                $"Cannot register Shokunin auth provider '{providerName}': '{names}' is already registered on this host.");
        }

        Services.AddSingleton(new ShokuninAuthRegistration(kind, providerName));
        return this;
    }

    /// <summary>
    /// Completes core engine, module, runtime, and lifecycle registrations after the caller's
    /// builder delegate has finished selecting persistence, auth, and custom steps.
    /// </summary>
    public void FinalizeCoreRegistrations()
    {
        Services.AddSingleton(RuntimeOptions);

        // Register the accumulated step registry and code workflows BEFORE module registration so
        // TryAddSingleton fallbacks yield to the host's configured maps.
        Services.TryAddSingleton<IStepTypeRegistry>(new StepTypeRegistry(_stepRegistrations.Values));
        Services.TryAddSingleton<ICodeWorkflowRegistry>(new CodeWorkflowRegistry(_codeWorkflows));

        // Explicit built-in module registrations (zero DependencyContext.Default reflection, safe
        // under PublishSingleFile=true).
        new WorkflowsModule().Register(Services, Configuration);
        new DefinitionsModule().Register(Services, Configuration);
        new EntitiesModule().Register(Services, Configuration);
        new DiscoveryModule().Register(Services, Configuration);

        foreach (var module in _extraModules)
        {
            module.Register(Services, Configuration);
        }

        // Default pass-through schema bootstrap coordinator; relational providers (Postgres) register
        // their locked coordinator earlier so TryAddSingleton keeps theirs intact.
        Services.TryAddSingleton<ISchemaBootstrapCoordinator, DirectSchemaBootstrapCoordinator>();

        // Statechart runtime services & catalog workflow registration.
        Services.AddSingleton<IWorkflowDefinitionRegistrar, CatalogWorkflowRegistrar>();
        AddStatechartRuntime(Services);
        Services.AddHostedService<ShokuninRuntimeHostedService>();
    }

    private static void AddStatechartRuntime(IServiceCollection services)
    {
        services.AddSingleton<StatechartCatalog>(sp => new StatechartCatalog(
            new ScopedTextResolver(sp.GetRequiredService<IServiceScopeFactory>()),
            sp.GetRequiredService<StatechartLoader>(),
            sp.GetRequiredService<IBinderRegistry>().Resolve("jmespath")));

        services.TryAddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();
        services.AddSingleton<IActivityLauncher, WorkflowActivityLauncher>();
        services.AddSingleton<ActivityOutcomeDispatcher>();
        services.AddSingleton<ActivityLifecycleSubscriber>();
        services.AddSingleton<ActivityStartupRecovery>();
        services.AddSingleton<DeadlineStartupRecovery>();
        services.AddSingleton<ActivitySweep>();
        services.AddSingleton<ParentNotificationCoordinator>();
        services.AddSingleton<IEntityTransitionObserver>(sp => sp.GetRequiredService<ParentNotificationCoordinator>());
    }

    private sealed class ScopedTextResolver(IServiceScopeFactory scopeFactory) : IDefinitionTextResolver
    {
        public async Task<string?> Resolve(string definitionId, int version, CancellationToken ct)
        {
            using var scope = scopeFactory.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IDefinitionTextResolver>()
                .Resolve(definitionId, version, ct);
        }
    }
}
