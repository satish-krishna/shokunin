using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using FastEndpoints;
using FastEndpoints.OpenApi;
using Medallion.Threading.Postgres;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Scalar.AspNetCore;
using Shokunin.Host.Security;
using Shokunin.Locking.Mongo;
using Shokunin.Locking.Postgres;
using Shokunin.Modules.Definitions.Persistence.FileSystem;
using Shokunin.Modules.Definitions.Persistence.Mongo;
using Shokunin.Modules.Definitions.Persistence.Postgres;
using Shokunin.Modules.Entities.Persistence.FileSystem;
using Shokunin.Modules.Entities.Persistence.Mongo;
using Shokunin.Modules.Entities.Persistence.Postgres;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.FileSystem;
using Shokunin.Persistence.Mongo;
using Shokunin.Persistence.Postgres;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Steps;
using Shokunin.Web;

namespace Shokunin.Host;

/// <summary>The store this deployment's data, schema, and locks live in.</summary>
public enum PersistenceProvider
{
    Postgres,
    Mongo,
    FileSystem,
}

/// <summary>
/// The ONE persistence provider a process composes, together with everything that provider needs in
/// order to be wired (ADR-0021). <paramref name="ConnectionString"/> holds the database connection
/// string for Postgres/Mongo or the root storage directory for FileSystem (containing <c>entities</c>,
/// <c>definitions</c>, and <c>commands</c> folders). <paramref name="DatabaseName"/> is required by
/// Mongo and unused by Postgres and FileSystem.
/// </summary>
public sealed record PersistenceSelection(
    PersistenceProvider Provider, string ConnectionString, string? DatabaseName);

/// <summary>
/// The service's composition root, parameterized on the persistence provider so the same wiring can
/// boot on either store. <c>Program.cs</c> makes the selection and calls the three members in order:
/// <see cref="ConfigureServices"/> before <c>Build()</c>, <see cref="InitializeSchema"/> after it and
/// before <c>Run()</c>, then <see cref="ConfigurePipeline"/>.
/// </summary>
public static class HostComposition
{
    public static void ConfigureServices(WebApplicationBuilder builder, PersistenceSelection selection)
    {
        builder.Host.UseServiceProviderFactory(
            new ValidatingPersistenceServiceProviderFactory(
                new DefaultServiceProviderFactory(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true,
                }),
                requireProvider: true));

        AddPersistence(builder.Services, selection);

        var moduleAssemblies = ModuleDiscovery.DiscoverAndRegister(builder.Services, builder.Configuration);

        // FastEndpoints 8.2.0 throws if it initializes and finds zero endpoint declarations. During
        // incremental construction the chassis (and early modules) carry no endpoints yet, so wire
        // FastEndpoints only for the module assemblies that actually declare a concrete endpoint.
        var endpointAssemblies = moduleAssemblies
            .Where(a => a.GetTypes().Any(t => typeof(IEndpoint).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false }))
            .ToArray();

        builder.Services.AddSingleton(new EndpointAssemblies(endpointAssemblies));

        if (endpointAssemblies.Length > 0)
        {
            builder.Services.AddFastEndpoints(o =>
            {
                o.DisableAutoDiscovery = true;
                o.Assemblies = endpointAssemblies;
            })
            .OpenApiDocument(o =>
            {
                o.Title = "Shokunin API";
                o.Version = "v1";
                // Emit OpenAPI 3.0.x (nullable: true) rather than 3.1 (type: ["string", "null"])
                // because @openapi-codegen/typescript 11.x maps 3.1 type arrays to `void`.
                o.ConfigureOpenApi = oa => oa.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_0;
            });
        }

        // The caller reaches a module as an ambient abstraction, never as HttpContext (ADR-0027).
        // Scoped, because JwtCurrentUser / LocalCurrentUser read the current request's validated principal.
        builder.Services.AddHttpContextAccessor();

        AddSecurity(builder);

        // Default deny: a request without a valid token never reaches an endpoint. An endpoint opts out
        // explicitly with AllowAnonymous, which SK0009 (Task 4) makes a visible, deliberate act.
        // One named policy per scope, so an endpoint's Policies(Shokunin.SharedKernel.Scopes.X) and a token's scope string
        // are the same constant and cannot drift apart.
        builder.Services.AddAuthorization(options =>
        {
            // Not a plain RequireAuthenticatedUser(): the fallback policy also has to let an
            // unauthenticated caller reach Swagger/Scalar. See AuthenticatedOrApiDocsRequirement and
            // ConfigurePipeline's remarks for why that carve-out lives in the POLICY rather than in
            // middleware ordering.
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .AddRequirements(new AuthenticatedOrApiDocsRequirement())
                .Build();

            foreach (var scope in Scopes.All)
            {
                options.AddPolicy(scope, policy => policy.Requirements.Add(new ScopeRequirement(scope)));
            }
        });

        builder.Services.AddSingleton<IAuthorizationHandler, ScopeHandler>();
        builder.Services.AddSingleton<IAuthorizationHandler, AuthenticatedOrApiDocsHandler>();

        AddStatechartRuntime(builder.Services);

        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);

        // One error contract for every failure class: FastEndpoints validation 400s, ResultEndpoint's
        // modeled 404/400/409, and the fallback 500 all serialize as ProblemDetails, so a caller writes
        // one parser instead of three.
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<FallbackExceptionHandler>();
    }

    /// <summary>
    /// The statechart runtime's SERVICES, wired at the composition root rather than in an
    /// auto-discovered IModule, for the reason <see cref="AddPersistence"/> is: auto-discovery
    /// enumerates every "Shokunin.Modules.*" assembly in the process's DependencyContext, and these
    /// services bind to whichever IEntityStore, IEntityLock, and workflow-core persistence provider the
    /// selected provider branch registered. They belong on that same reviewed selection, not in a
    /// module that cannot see it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Services here, LIFECYCLE elsewhere -- read this before assuming the runtime is
    /// composition-root-owned end to end.</b> This method registers the runtime's services and nothing
    /// more. Starting them is Shokunin.Modules.Workflows.WorkflowsInitializer's job: it registers
    /// TransitionWorkflow and the two escalation workflows in workflow-core's registry, calls
    /// ActivityLifecycleSubscriber.Subscribe(), and starts ActivitySweep. That split is deliberate --
    /// all three hang off workflow-core's own host start and stop, which the Workflows module owns via
    /// its IHostedService, and there is no second place in this process that owns that lifecycle.
    /// </para>
    /// <para>
    /// The cost is real and is stated plainly rather than papered over: a host composed WITHOUT the
    /// Workflows module gets every service below registered and none of them started. No transition
    /// workflow is registered, no activity outcome is routed back, no sweep runs -- a fully wired,
    /// fully inert statechart runtime. Resolving that (an IHostedService owned alongside these
    /// registrations, ordered after workflow-core's host start) is recorded in ROADMAP.md as a known
    /// structural wrinkle for a later slice, not fixed here.
    /// </para>
    /// <para>
    /// ApplyTransitionStep and EnterStateStep are registered explicitly and deliberately.
    /// TransitionWorkflow is hand-built rather than loader-built, so it gets none of the loader's
    /// ValidateStepConstructible protection: an unregistered DI-dependent step there does not throw,
    /// it stalls the workflow instance forever.
    /// StatechartLoader is NOT registered here. The Definitions module already owns it as a singleton,
    /// and a second registration would give the catalog a loader that is not the module's.
    /// </para>
    /// </remarks>
    private static void AddStatechartRuntime(IServiceCollection services)
    {
        // Scope-per-call, never a captured scoped service: StatechartCatalog is a singleton and
        // CatalogDefinitionTextResolver sits over a scoped store. ValidateScopes is on deliberately,
        // so a captured field here would throw at first resolution rather than fail quietly.
        // Statechart guards are JMESPath by ADR-0017, so the binder is asked for by name rather than
        // taken from the registry's JSONPath default.
        services.AddSingleton<StatechartCatalog>(sp => new StatechartCatalog(
            new ScopedTextResolver(sp.GetRequiredService<IServiceScopeFactory>()),
            sp.GetRequiredService<StatechartLoader>(),
            sp.GetRequiredService<IBinderRegistry>().Resolve("jmespath")));

        // The dispatcher's and ApplyTransitionStep's clock. One registration, so a future test host
        // can substitute a fixed clock in exactly one place.
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // The two escalation workflows' own DI-dependent steps. EnterStateStep arms that pair on entry
        // to any deadline-bearing state, and they are hand-built too, so the same fail-silently trap
        // applies to their steps as to the transition workflow's.
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();
        services.AddSingleton<IActivityLauncher, WorkflowActivityLauncher>();
        services.AddSingleton<ActivityOutcomeDispatcher>();
        services.AddSingleton<ActivityLifecycleSubscriber>();
        services.AddSingleton<ActivityStartupRecovery>();
        services.AddSingleton<ActivitySweep>();
    }

    private static void AddSecurity(WebApplicationBuilder builder)
    {
        var modeValue = builder.Configuration["Security:Mode"];
        if (string.IsNullOrWhiteSpace(modeValue)
            || string.Equals(modeValue, LocalTokenDefaults.JwtModeValue, StringComparison.OrdinalIgnoreCase))
        {
            // The authority is required. A host that cannot name its identity provider must fail at startup
            // rather than boot with authentication quietly disabled -- that failure mode is the whole reason
            // this slice exists. The check is null-OR-BLANK, not merely null: the deployed appsettings.json
            // ships this key present but empty on purpose (so a deployment fails on a missing VALUE rather
            // than a missing SECTION), which means the key is never actually null in that file -- a bare `??`
            // null-check would never fire against it, and a deployment that forgot to set the real value
            // would sail straight past this guard.
            var authorityValue = builder.Configuration["Security:Authority"];
            var authority = string.IsNullOrWhiteSpace(authorityValue)
                ? throw new InvalidOperationException("Security:Authority is not configured.")
                : authorityValue;

            // Audience is required for the same reason authority is: a deployment that never set it must
            // fail loudly rather than boot with a no-op check. "account" -- the value every client-scope
            // default handed out on every Keycloak realm -- is not a safe fallback: it appears in the aud
            // of essentially every token any client of any realm mints, so falling back to it validates
            // nothing and accepts a token minted for an entirely different client (whole-branch review,
            // Finding 4). The dev realm now mints a real audience via the shokunin-api client scope
            // (tools/keycloak/setup-realm.sh); see appsettings.Development.json for the value.
            var audienceValue = builder.Configuration["Security:Audience"];
            var audience = string.IsNullOrWhiteSpace(audienceValue)
                ? throw new InvalidOperationException("Security:Audience is not configured.")
                : audienceValue;

            builder.Services
                .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.Authority = authority;
                    options.Audience = audience;
                    // Development runs Keycloak over plain HTTP from docker-compose. Production does not.
                    options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
                });

            builder.Services.AddScoped<ICurrentUser, JwtCurrentUser>();
            builder.Services.AddSingleton(new LocalAuthorizationState(IsLocal: false));
            return;
        }

        if (string.Equals(modeValue, LocalTokenDefaults.LocalModeValue, StringComparison.OrdinalIgnoreCase))
        {
            var localTokenValue = builder.Configuration["Security:LocalToken"];
            var localToken = string.IsNullOrWhiteSpace(localTokenValue)
                ? throw new InvalidOperationException("Security:LocalToken is not configured.")
                : localTokenValue;

            var localActorValue = builder.Configuration["Security:LocalActor"];
            var localActor = string.IsNullOrWhiteSpace(localActorValue)
                ? LocalTokenDefaults.DefaultActor
                : localActorValue;

            LoopbackAddressValidator.ValidateConfiguration(
                builder.Configuration,
                builder.WebHost.GetSetting(WebHostDefaults.ServerUrlsKey));

            builder.Services
                .AddAuthentication(LocalTokenDefaults.AuthenticationScheme)
                .AddScheme<LocalTokenAuthenticationOptions, LocalTokenAuthenticationHandler>(
                    LocalTokenDefaults.AuthenticationScheme,
                    options =>
                    {
                        options.ExpectedToken = localToken;
                        options.Actor = localActor;
                    });

            builder.Services.AddScoped<ICurrentUser, LocalCurrentUser>();
            builder.Services.AddHostedService<LoopbackBindingGuardService>();
            builder.Services.AddSingleton(new LocalAuthorizationState(IsLocal: true));
            return;
        }

        throw new InvalidOperationException(
            $"Unsupported Security:Mode '{modeValue}'. Expected '{LocalTokenDefaults.JwtModeValue}' or '{LocalTokenDefaults.LocalModeValue}'.");
    }

    /// <summary>
    /// Resolves the scoped IDefinitionTextResolver inside a scope it creates and disposes per call,
    /// so the singleton StatechartCatalog never holds one.
    /// </summary>
    private sealed class ScopedTextResolver(IServiceScopeFactory scopeFactory) : IDefinitionTextResolver
    {
        public async Task<string?> Resolve(string definitionId, int version, CancellationToken ct)
        {
            using var scope = scopeFactory.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IDefinitionTextResolver>()
                .Resolve(definitionId, version, ct);
        }
    }

    /// <summary>
    /// The composition root's ONE explicit persistence entry point (ADR-0021). Deliberately NOT an
    /// auto-discovered IModule: see Shokunin.Host.csproj's remarks on why auto-discovery of provider
    /// persistence would let a process that references BOTH providers' persistence assemblies (which
    /// this deployable now does, so that either can be composed) wire up both providers at once.
    /// Exactly one branch runs per process, and which one is a reviewed edit in Program.cs.
    /// The provider's lock substrate is registered on the same branch, which points the statechart
    /// per-entity lock AND workflow-core's own host-level lock at the selected store (ADR-0025).
    /// </summary>
    private static void AddPersistence(IServiceCollection services, PersistenceSelection selection)
    {
        switch (selection.Provider)
        {
            case PersistenceProvider.Postgres:
                services.AddPostgresPersistence(selection.ConnectionString, TimeSpan.FromMilliseconds(250));
                services.AddDefinitionsPostgresPersistence(selection.ConnectionString);
                services.AddEntitiesPostgresPersistence(selection.ConnectionString);
                services.AddPostgresLocking(selection.ConnectionString);
                return;

            case PersistenceProvider.Mongo:
            {
                var databaseName = selection.DatabaseName
                    ?? throw new InvalidOperationException(
                        "Workflows:DatabaseName is required when the Mongo provider is selected.");

                services.AddMongoPersistence(selection.ConnectionString, databaseName, TimeSpan.FromMilliseconds(250));
                services.AddDefinitionsMongoPersistence();
                services.AddEntitiesMongoPersistence();
                services.AddMongoLocking(selection.ConnectionString, databaseName);
                return;
            }

            case PersistenceProvider.FileSystem:
            {
                var rootDirectory = FileSystemPathGuard.NormalizeRoot(selection.ConnectionString);

                // Leave definitionsDirectory null here: DefinitionsModule already registers
                // CatalogDefinitionTextResolver as IDefinitionTextResolver over IDefinitionStore.
                services.AddFileSystemPersistence(
                    entitiesDirectory: Path.Combine(rootDirectory, "entities"),
                    definitionsDirectory: null,
                    pollInterval: TimeSpan.FromMilliseconds(250));
                services.AddDefinitionsFileSystemPersistence(Path.Combine(rootDirectory, "definitions"));
                services.AddEntitiesFileSystemPersistence(Path.Combine(rootDirectory, "commands"));
                return;
            }

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(selection),
                    selection.Provider,
                    $"Unsupported persistence provider '{selection.Provider}'.");
        }
    }

    /// <summary>
    /// Runs every registered ISchemaInitializer after Build() and before Run() -- ahead of every
    /// IHostedService, including WorkflowsInitializer, which starts the workflow host.
    /// </summary>
    /// <remarks>
    /// Schema comes from the assembly that owns the data (ADR-0029), so it is no longer created
    /// pre-Build the way EnsureCreated once was: each provider adapter registers its own
    /// ISchemaInitializer, DI-resolved here.
    /// The advisory lease is Postgres-only, and deliberately so. EF Core 8.0.17 has no migration lock
    /// (that arrived in EF Core 9), so concurrent pods must be serialized by us. Mongo needs no lease:
    /// createIndexes is idempotent and serialized server-side (ADR-0029), and a lease built from a
    /// Postgres connection string is one a Mongo-configured host could not acquire at boot anyway.
    /// A failure to acquire the lease surfaces as a TimeoutException rather than letting a pod start
    /// unmigrated.
    /// </remarks>
    public static async Task InitializeSchema(WebApplication app, PersistenceSelection selection)
    {
        if (selection.Provider != PersistenceProvider.Postgres)
        {
            await RunInitializers(app);
            return;
        }

        // The explicit interface type is required, not a style choice.
        // PostgresDistributedSynchronizationProvider exposes only a CreateLock overload taking a
        // PostgresAdvisoryLockKey; IDistributedLockProvider.CreateLock(string) is an explicit interface
        // implementation, and only that path hashes a descriptive name into a 64-bit advisory key,
        // which is what lets SchemaBootstrap.LockName be readable rather than a number.
        Medallion.Threading.IDistributedLockProvider schemaLockProvider =
            new PostgresDistributedSynchronizationProvider(selection.ConnectionString);
        await using (await schemaLockProvider.CreateLock(SchemaBootstrap.LockName)
            .AcquireAsync(TimeSpan.FromSeconds(30), CancellationToken.None))
        {
            await RunInitializers(app);
        }
    }

    private static async Task RunInitializers(WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        foreach (var initializer in scope.ServiceProvider.GetServices<ISchemaInitializer>())
        {
            await initializer.Initialize(CancellationToken.None);
        }
    }

    /// <summary>
    /// The OpenAPI document endpoint (mapped by <c>MapOpenApi</c>) and Scalar's UI both live under
    /// these two path prefixes. Used by <see cref="AuthenticatedOrApiDocsHandler"/> to scope the
    /// default-deny fallback policy away from them.
    /// </summary>
    internal static bool IsApiDocsPath(PathString path) =>
        path.StartsWithSegments("/openapi") || path.StartsWithSegments("/scalar");

    public static void ConfigurePipeline(WebApplication app)
    {
        if (app.Services.GetRequiredService<LocalAuthorizationState>().IsLocal)
        {
            LoopbackAddressValidator.ValidateUrls(app.Urls);
        }

        app.UseExceptionHandler();

        // UseFastEndpoints MUST run after UseAuthentication/UseAuthorization (so FastEndpoints' own
        // routes stay behind default-deny) and BEFORE MapOpenApi (so FastEndpoints' serializer
        // options are configured before OpenAPI schemas are generated).
        //
        // OpenAPI/Scalar expose only the API's SHAPE, not the data behind it, and gating them breaks
        // legitimate tooling that has no reason to hold a bearer token -- this repo's own
        // tools/codegen/dump-spec.ts included, which boots the host and fetches /openapi/v1.json
        // unauthenticated. The FallbackPolicy itself exempts them (see
        // AuthenticatedOrApiDocsRequirement, registered in ConfigureServices): UseAuthentication/
        // UseAuthorization keep running unconditionally for every request, and the policy explicitly
        // succeeds for an unauthenticated caller ONLY when IsApiDocsPath matches the request path.
        app.UseAuthentication();
        app.UseAuthorization();

        var endpointAssemblies = app.Services.GetRequiredService<EndpointAssemblies>();
        if (endpointAssemblies.Assemblies.Length > 0)
        {
            app.UseFastEndpoints(c =>
            {
                c.Errors.UseProblemDetails();
                c.Serializer.Options.Converters.Add(
                    new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
            });
            app.MapOpenApi();
            app.MapScalarApiReference(o => o.WithOpenApiRoutePattern("/openapi/v1.json"));
        }

        // A liveness probe cannot present a bearer token, so this route opts out of the fallback
        // policy explicitly -- an availability requirement, not an authorization choice.
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") })
            .AllowAnonymous();
    }

    /// <summary>
    /// Carries the module assemblies that declare at least one concrete endpoint from
    /// <see cref="ConfigureServices"/> to <see cref="ConfigurePipeline"/>, so the question of whether
    /// FastEndpoints was wired is answered once and both halves stay in lockstep.
    /// </summary>
    private sealed record EndpointAssemblies(Assembly[] Assemblies);

    private sealed record LocalAuthorizationState(bool IsLocal);
}
