using System.Reflection;
using FastEndpoints;
using FastEndpoints.Swagger;
using Medallion.Threading.Postgres;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Scalar.AspNetCore;
using Shokunin.Host.Security;
using Shokunin.Locking.Mongo;
using Shokunin.Locking.Postgres;
using Shokunin.Modules.Definitions.Persistence.Mongo;
using Shokunin.Modules.Definitions.Persistence.Postgres;
using Shokunin.Modules.Workflows.Persistence.Mongo;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Mongo;
using Shokunin.Persistence.Postgres;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Host;

/// <summary>The store this deployment's data, schema, and locks live in.</summary>
public enum PersistenceProvider
{
    Postgres,
    Mongo,
}

/// <summary>
/// The ONE persistence provider a process composes, together with everything that provider needs in
/// order to be wired (ADR-0021). <paramref name="DatabaseName"/> is required by Mongo and unused by
/// Postgres, whose connection string already names the database.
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
        builder.Host.UseDefaultServiceProvider((_, options) =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });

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
            .SwaggerDocument(o => o.DocumentSettings = s =>
            {
                s.Title = "Shokunin API";
                s.Version = "v1";
            });
        }

        // The caller reaches a module as an ambient abstraction, never as HttpContext (ADR-0027).
        // Scoped, because the header implementation reads the current request.
        builder.Services.AddHttpContextAccessor();

        var allowActorHeader = builder.Configuration.GetValue<bool>("Security:AllowActorHeader");
        if (allowActorHeader)
        {
            // Development only. Registering the implementation conditionally, rather than having one
            // implementation branch on the flag, means the header-reading code is not in the container at
            // all in a deployed host.
            builder.Services.AddScoped<ICurrentUser, HeaderCurrentUser>();
        }
        else
        {
            builder.Services.AddScoped<ICurrentUser, AnonymousCurrentUser>();
        }

        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);

        // One error contract for every failure class: FastEndpoints validation 400s, ResultEndpoint's
        // modeled 404/400/409, and the fallback 500 all serialize as ProblemDetails, so a caller writes
        // one parser instead of three.
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<FallbackExceptionHandler>();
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
        if (selection.Provider == PersistenceProvider.Postgres)
        {
            services.AddPostgresPersistence(selection.ConnectionString, TimeSpan.FromMilliseconds(250));
            services.AddTriagePostgresPersistence(selection.ConnectionString);
            services.AddDefinitionsPostgresPersistence(selection.ConnectionString);
            services.AddPostgresLocking(selection.ConnectionString);
            return;
        }

        var databaseName = selection.DatabaseName
            ?? throw new InvalidOperationException(
                "Workflows:DatabaseName is required when the Mongo provider is selected.");

        services.AddMongoPersistence(selection.ConnectionString, databaseName, TimeSpan.FromMilliseconds(250));
        services.AddTriageMongoPersistence();
        services.AddDefinitionsMongoPersistence();
        services.AddMongoLocking(selection.ConnectionString, databaseName);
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

    public static void ConfigurePipeline(WebApplication app)
    {
        app.UseExceptionHandler();

        var endpointAssemblies = app.Services.GetRequiredService<EndpointAssemblies>();
        if (endpointAssemblies.Assemblies.Length > 0)
        {
            app.UseFastEndpoints(c => c.Errors.UseProblemDetails());
            // Inside the same guard as UseFastEndpoints: the document is generated from the endpoints, so
            // with none registered there is nothing to describe and SwaggerDocument was never called.
            app.UseSwaggerGen();
            app.MapScalarApiReference(o => o.WithOpenApiRoutePattern("/swagger/v1/swagger.json"));
        }

        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") });
    }

    /// <summary>
    /// Carries the module assemblies that declare at least one concrete endpoint from
    /// <see cref="ConfigureServices"/> to <see cref="ConfigurePipeline"/>, so the question of whether
    /// FastEndpoints was wired is answered once and both halves stay in lockstep.
    /// </summary>
    private sealed record EndpointAssemblies(Assembly[] Assemblies);
}
