using FastEndpoints;
using FastEndpoints.Swagger;
using Medallion.Threading.Postgres;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Scalar.AspNetCore;
using Shokunin.Host;
using Shokunin.Host.Security;
using Shokunin.Modules.Definitions.Persistence.Postgres;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Postgres;
using Shokunin.SharedKernel;
using Shokunin.Web;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseDefaultServiceProvider((_, options) =>
{
    options.ValidateScopes = true;
    options.ValidateOnBuild = true;
});

// The composition root's ONE explicit persistence entry point (ADR-0021, persistence-provider-
// rework Task 8) -- Postgres for this deployment. Deliberately NOT an auto-discovered IModule:
// see Shokunin.Host.csproj's remarks on why auto-discovery of provider persistence would let a
// process that also references the Mongo persistence assembly (e.g. the integration test host)
// wire up both providers at once. Read eagerly here, synchronously, before builder.Build() --
// matches the eager-config contract WorkflowsModule.Register already relies on, so a
// WebApplicationFactory-based test must inject config via environment variables set before the
// host builds (see SkeletonAppFactory's remarks).
var connectionString = builder.Configuration["Workflows:ConnectionString"]
    ?? throw new InvalidOperationException("Workflows:ConnectionString is not configured.");
builder.Services.AddPostgresPersistence(connectionString, TimeSpan.FromMilliseconds(250));
builder.Services.AddTriagePostgresPersistence(connectionString);
builder.Services.AddDefinitionsPostgresPersistence(connectionString);

var moduleAssemblies = ModuleDiscovery.DiscoverAndRegister(builder.Services, builder.Configuration);

// FastEndpoints 8.2.0 throws if it initializes and finds zero endpoint declarations. During
// incremental construction the chassis (and early modules) carry no endpoints yet, so wire
// FastEndpoints only for the module assemblies that actually declare a concrete endpoint.
var endpointAssemblies = moduleAssemblies
    .Where(a => a.GetTypes().Any(t => typeof(IEndpoint).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false }))
    .ToArray();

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

var app = builder.Build();

// Schema comes from the assembly that owns the data (ADR-0029), so it is no longer created
// pre-Build the way EnsureCreated once was: each provider adapter registers its own
// ISchemaInitializer, DI-resolved here. Running immediately after Build() and before Run() keeps
// the ordering the old pre-Build code had -- ahead of every IHostedService, including
// WorkflowsInitializer, which starts the workflow host. EF Core 8.0.17 has no migration lock (that
// arrived in EF Core 9), so concurrent pods must be serialized by us: the whole loop runs inside a
// single Postgres advisory lock lease, acquired directly against Medallion (not via
// PostgresLockingRegistration.AddPostgresLocking, which would also repoint workflow-core's own
// host-level lock at Postgres -- out of scope here). A failure to acquire the lease surfaces as a
// TimeoutException rather than letting a pod start unmigrated.
// The lease is Postgres-host-specific, not the general mechanism: it wraps EVERY registered
// initializer -- including a Mongo one, were any registered -- in an advisory lock built from
// Workflows:ConnectionString, which a Mongo-configured host could not acquire at boot. This host
// composes Postgres only, so no such configuration exists today.
// The explicit interface type on this variable is required, not a style choice.
// PostgresDistributedSynchronizationProvider exposes only a CreateLock overload taking a
// PostgresAdvisoryLockKey; IDistributedLockProvider.CreateLock(string) is an explicit interface
// implementation. Only the interface path hashes a descriptive name into a 64-bit advisory key,
// which is what lets SchemaBootstrap.LockName be readable rather than a number.
Medallion.Threading.IDistributedLockProvider schemaLockProvider =
    new PostgresDistributedSynchronizationProvider(connectionString);
await using (await schemaLockProvider.CreateLock(SchemaBootstrap.LockName)
    .AcquireAsync(TimeSpan.FromSeconds(30), CancellationToken.None))
{
    using var schemaScope = app.Services.CreateScope();
    foreach (var initializer in schemaScope.ServiceProvider.GetServices<ISchemaInitializer>())
    {
        await initializer.Initialize(CancellationToken.None);
    }
}

app.UseExceptionHandler();
if (endpointAssemblies.Length > 0)
{
    app.UseFastEndpoints(c => c.Errors.UseProblemDetails());
    // Inside the same guard as UseFastEndpoints: the document is generated from the endpoints, so
    // with none registered there is nothing to describe and SwaggerDocument was never called.
    app.UseSwaggerGen();
    app.MapScalarApiReference(o => o.WithOpenApiRoutePattern("/swagger/v1/swagger.json"));
}
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") });
app.Run();

// Exposed so the integration tests can drive the host through WebApplicationFactory.
public partial class Program;

/// <summary>Names the single, deployment-wide Postgres advisory lock key the schema-bootstrap loop
/// acquires (Task 7, provider-owned-schema) so exactly one pod runs migrations at a time.</summary>
internal static class SchemaBootstrap
{
    public const string LockName = "shokunin-schema-bootstrap";
}
