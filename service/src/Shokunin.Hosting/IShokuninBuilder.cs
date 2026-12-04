using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.SharedKernel;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Metadata;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Hosting;

/// <summary>
/// Categorizes the authentication/identity provider registered on a Shokunin host so build-time
/// validation can enforce fail-fast default-deny and prevent <see cref="InProcess"/> identity from
/// ever being wired onto an HTTP host.
/// </summary>
public enum ShokuninAuthKind
{
    InProcess,
    HttpJwt,
    HttpLocalToken,
    HttpCustom,
}

/// <summary>
/// Marker singleton placed in <see cref="IServiceCollection"/> by an authentication or in-process
/// identity registration so build-time validation guarantees exactly one auth provider is active.
/// </summary>
public sealed record ShokuninAuthRegistration(ShokuninAuthKind Kind, string ProviderName);

/// <summary>
/// Runtime tuning options for the Shokunin workflow and statechart host lifecycle.
/// </summary>
public sealed class ShokuninRuntimeOptions
{
    /// <summary>
    /// How often <c>ActivitySweep</c> reconciles finished activity workflows missed by the live
    /// lifecycle event subscriber. Defaults to 30 seconds.
    /// </summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// When <see langword="true"/> (default), host startup pages through all active
    /// <c>DefinitionKind.Workflow</c> entries in <c>IDefinitionStore</c> and registers them into
    /// WorkflowCore's <see cref="IWorkflowRegistry"/> before starting the workflow host and running
    /// <c>ActivityStartupRecovery</c>.
    /// </summary>
    public bool LoadCatalogWorkflowsOnStartup { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), attaches <see cref="ValidatingShokuninServiceProviderFactory"/>
    /// to <c>IHostApplicationBuilder</c> so single-persistence-provider and auth-provider invariants
    /// fail fast at <c>Build()</c>. Set to <see langword="false"/> only if your app supplies its own
    /// third-party DI container factory (and call <c>services.ValidateShokuninRegistrations(...)</c>
    /// explicitly instead).
    /// </summary>
    public bool UseValidatingServiceProviderFactory { get; set; } = true;
}

/// <summary>
/// Fluent builder for composing a headless or web Shokunin host: choose one persistence provider,
/// choose one identity/authentication provider, register custom workflow steps, and configure
/// runtime options.
/// </summary>
public interface IShokuninBuilder
{
    IServiceCollection Services { get; }

    IConfiguration Configuration { get; }

    ShokuninRuntimeOptions RuntimeOptions { get; }

    /// <summary>
    /// Registers a concrete workflow step type implementing <see cref="IStepMetadata"/> both in DI
    /// (as transient) and in <see cref="IStepTypeRegistry"/> under <paramref name="logicalName"/>.
    /// </summary>
    IShokuninBuilder AddStep<TStep>(string logicalName)
        where TStep : class, IStepBody, IStepMetadata;

    /// <summary>
    /// Registers a concrete third-party <see cref="IStepBody"/> step type with explicit
    /// <see cref="StepMetadata"/> both in DI (as transient) and in <see cref="IStepTypeRegistry"/>
    /// under <paramref name="logicalName"/>.
    /// </summary>
    IShokuninBuilder AddStep<TStep>(string logicalName, StepMetadata metadata)
        where TStep : class, IStepBody;

    /// <summary>
    /// Registers a concrete workflow step <paramref name="stepType"/> both in DI (as transient) and in
    /// <see cref="IStepTypeRegistry"/> under <paramref name="logicalName"/>. When <paramref name="metadata"/>
    /// is null, <paramref name="stepType"/> must implement <see cref="IStepMetadata"/>.
    /// </summary>
    IShokuninBuilder AddStep(string logicalName, Type stepType, StepMetadata? metadata = null);

    /// <summary>
    /// Registers a programmatic <see cref="WorkflowDefinition"/> with its mandatory
    /// <see cref="WorkflowMetadata"/> so it is registered in WorkflowCore at host startup and exposed
    /// through Shokunin discovery.
    /// </summary>
    IShokuninBuilder AddWorkflow(
        WorkflowDefinition definition,
        WorkflowMetadata metadata,
        string? inputLanguage = null,
        IReadOnlyList<string>? referencedStepTypes = null);

    /// <summary>Registers an additional <see cref="IModule"/> implementation explicitly.</summary>
    IShokuninBuilder AddModule<TModule>() where TModule : class, IModule, new();

    /// <summary>Registers an additional <see cref="IModule"/> instance explicitly.</summary>
    IShokuninBuilder AddModule(IModule module);

    /// <summary>Configures runtime options such as sweep interval and catalog workflow loading.</summary>
    IShokuninBuilder ConfigureRuntime(Action<ShokuninRuntimeOptions> configure);

    /// <summary>
    /// Records the host's chosen authentication/identity provider marker. Throws immediately if a
    /// different auth provider was already registered on this builder.
    /// </summary>
    IShokuninBuilder RegisterAuthProvider(ShokuninAuthKind kind, string providerName);
}

/// <summary>
/// Fixed <see cref="ICurrentUser"/> for single-user headless desktop, CLI, or worker apps running
/// Shokunin in-process without HTTP.
/// </summary>
public sealed class InProcessCurrentUser : ICurrentUser
{
    public InProcessCurrentUser(string actor = "user:local", IEnumerable<string>? scopes = null)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            throw new ArgumentException("Actor must be a non-empty string.", nameof(actor));
        }

        Actor = actor;
        Scopes = (scopes ?? SharedKernel.Scopes.All).ToHashSet(StringComparer.Ordinal);
    }

    public bool IsAuthenticated => true;

    public string? Actor { get; }

    public IReadOnlySet<string> Scopes { get; }
}
