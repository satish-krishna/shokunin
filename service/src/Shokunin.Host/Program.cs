using Shokunin.Host;

var builder = WebApplication.CreateBuilder(args);

// Read eagerly, synchronously, before Build() -- this matches the contract WorkflowsModule.Register
// already relies on, and is why a WebApplicationFactory-based test injects configuration through
// process environment variables rather than ConfigureAppConfiguration. See SkeletonAppFactory.
var connectionString = builder.Configuration["Workflows:ConnectionString"]
    ?? throw new InvalidOperationException("Workflows:ConnectionString is not configured.");

// The deployable's ONE selected provider, chosen here in code (ADR-0021). There is deliberately no
// Workflows:Provider key: moving this deployment to Mongo is a reviewed one-line edit, not a runtime
// toggle.
var selection = new PersistenceSelection(
    PersistenceProvider.Postgres, connectionString, builder.Configuration["Workflows:DatabaseName"]);

HostComposition.ConfigureServices(builder, selection);

var app = builder.Build();
await HostComposition.InitializeSchema(app, selection);
HostComposition.ConfigurePipeline(app);
app.Run();

// Exposed so the integration tests can drive the host through WebApplicationFactory.
public partial class Program;

/// <summary>Names the single, deployment-wide Postgres advisory lock key the schema-bootstrap loop
/// acquires (Task 7, provider-owned-schema) so exactly one pod runs migrations at a time.</summary>
internal static class SchemaBootstrap
{
    public const string LockName = "shokunin-schema-bootstrap";
}
