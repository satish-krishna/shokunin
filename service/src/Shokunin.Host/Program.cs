using FastEndpoints;
using FastEndpoints.Swagger;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Scalar.AspNetCore;
using Shokunin.Host;
using Shokunin.Host.Security;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.Persistence.EntityFramework;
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

// AddPostgresPersistence/AddTriagePostgresPersistence deliberately do not create their contexts'
// schema (entities/transition_log for the engine's StatechartDbContext, triage_decisions for this
// module's own TriageDbContext, per ADR-0029's split) -- that stays the composition root's job,
// same as workflow-core's own UsePostgreSQL(canCreateDB: true, canMigrateDB: true) call above owns
// its own schema. Short-lived DbContexts/EfSchemaInitializers built directly off the connection
// string (mirroring the engine and service test fixtures' own pattern) are enough; no DI
// resolution is needed or possible yet -- this runs before builder.Build(). Database.EnsureCreated
// is deliberately NOT used here for a second context against an already-seeded database: EF only
// creates schema objects the first time a given PHYSICAL database is seen, so a second
// EnsureCreated call against the same database (now that this module's table lives in a separate
// DbContext) would be a silent no-op -- see StatechartDbContext's remarks. Each EfSchemaInitializer
// instead runs its own context's migrations, tracked independently via that context's own
// migrations history table, so both contexts' tables get created regardless of call order.
using (var schemaContext = new StatechartDbContext(
    new DbContextOptionsBuilder<StatechartDbContext>()
        .UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
            npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
        })
        .Options))
{
    await new EfSchemaInitializer<StatechartDbContext>(schemaContext, StatechartSchema.ProbeTable)
        .Initialize(CancellationToken.None);
}

using (var triageSchemaContext = new TriageDbContext(
    new DbContextOptionsBuilder<TriageDbContext>()
        .UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(TriageSchema.MigrationsAssembly);
            npgsql.MigrationsHistoryTable(TriageSchema.HistoryTable);
        })
        .Options))
{
    await new EfSchemaInitializer<TriageDbContext>(triageSchemaContext, TriageSchema.ProbeTable)
        .Initialize(CancellationToken.None);
}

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
