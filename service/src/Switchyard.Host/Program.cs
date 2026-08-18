using FastEndpoints;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Switchyard.Host;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseDefaultServiceProvider((_, options) =>
{
    options.ValidateScopes = true;
    options.ValidateOnBuild = true;
});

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
    });
}

builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);

var app = builder.Build();
if (endpointAssemblies.Length > 0)
{
    app.UseFastEndpoints();
}
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") });
app.Run();

// Exposed so the integration tests can drive the host through WebApplicationFactory.
public partial class Program;
