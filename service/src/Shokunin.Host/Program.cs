using Shokunin.Host;

var builder = WebApplication.CreateBuilder(args);

// Read eagerly, synchronously, before Build() -- this matches the contract WebApplicationFactory
// tests rely on via environment variables. Defaults to `<UserProfile>/.shokunin` when unset.
var storePath = HostComposition.ResolveFileSystemStorePath(builder.Configuration);

// The deployable's ONE selected provider, chosen here in code (ADR-0021). There is deliberately no
// Workflows:Provider key: moving this deployment to Postgres or Mongo is a reviewed one-line edit,
// not a runtime toggle.
var selection = new PersistenceSelection(
    PersistenceProvider.FileSystem, storePath, builder.Configuration["Workflows:DatabaseName"]);

HostComposition.ConfigureServices(builder, selection);

var app = builder.Build();
await HostComposition.InitializeSchema(app, selection);
HostComposition.ConfigurePipeline(app);
app.Run();

// Exposed so the integration tests can drive the host through WebApplicationFactory.
public partial class Program;
