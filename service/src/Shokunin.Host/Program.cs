using Shokunin.Host;

var builder = WebApplication.CreateBuilder(args);

// Read eagerly, synchronously, before Build() -- this matches the contract WebApplicationFactory
// tests rely on via environment variables. See SkeletonAppFactory.
var connectionString = builder.Configuration["Workflows:ConnectionString"]
    ?? throw new InvalidOperationException("Workflows:ConnectionString is not configured.");

// The deployable's ONE selected provider, chosen here in code (ADR-0021). There is deliberately no
// Workflows:Provider key: moving this deployment to Mongo or FileSystem is a reviewed one-line edit,
// not a runtime toggle.
var selection = new PersistenceSelection(
    PersistenceProvider.Postgres, connectionString, builder.Configuration["Workflows:DatabaseName"]);

HostComposition.ConfigureServices(builder, selection);

var app = builder.Build();
await HostComposition.InitializeSchema(app, selection);
HostComposition.ConfigurePipeline(app);
app.Run();

// Exposed so the integration tests can drive the host through WebApplicationFactory.
public partial class Program;
