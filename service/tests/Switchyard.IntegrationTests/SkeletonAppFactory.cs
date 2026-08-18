using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EphemeralMongo;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Switchyard.IntegrationTests;

/// <summary>Boots Switchyard.Host over an ephemeral single-node replica-set Mongo (workflow-core
/// needs transactions), injecting the connection settings the Workflows module reads at
/// registration. Task 4 subclasses/extends this to stub the toy API client.</summary>
/// <remarks>
/// Config is injected via process environment variables (the ASP.NET Core "__" section
/// delimiter), not <c>ConfigureAppConfiguration</c>. <c>WorkflowsModule.Register</c> reads
/// <c>Workflows:ConnectionString</c> eagerly, synchronously, before <c>WebApplicationBuilder.
/// Build()</c> runs -- but <c>WebApplicationFactory</c>'s <c>ConfigureWebHost</c>/
/// <c>ConfigureAppConfiguration</c> hook is only invoked from inside the deferred host-building
/// pipeline that <c>Build()</c> itself drives, which is too late for that eager read (verified:
/// the delegate fires strictly after Program.cs's own pre-Build code already ran). Environment
/// variables sidestep this: <c>WebApplication.CreateBuilder(args)</c> reads
/// <c>Environment.GetEnvironmentVariables()</c> synchronously as part of construction, in the
/// same test process, so setting them before <c>CreateClient()</c> triggers <c>Program.Main</c>
/// guarantees they are visible by the time <c>Register</c> reads configuration.
/// </remarks>
public class SkeletonAppFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private IMongoRunner? _runner;

    public string ConnectionString { get; private set; } = "";
    public string DatabaseName => "switchyard_skeleton";

    public async Task InitializeAsync()
    {
        _runner = await MongoRunner.RunAsync(new MongoRunnerOptions { UseSingleNodeReplicaSet = true });
        ConnectionString = _runner.ConnectionString;

        Environment.SetEnvironmentVariable("Workflows__ConnectionString", ConnectionString);
        Environment.SetEnvironmentVariable("Workflows__DatabaseName", DatabaseName);
        Environment.SetEnvironmentVariable("Workflows__ApiUrl", "http://toy-api.local/echo");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Belt-and-suspenders: also registers as an in-memory source for anything that reads
        // configuration lazily (e.g. IOptions<WorkflowsOptions>) after Build() completes. The
        // environment variables set in InitializeAsync are what satisfy WorkflowsModule's eager
        // pre-Build read; see the class remarks for why ConfigureAppConfiguration alone cannot.
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workflows:ConnectionString"] = ConnectionString,
                ["Workflows:DatabaseName"] = DatabaseName,
                ["Workflows:ApiUrl"] = "http://toy-api.local/echo",
            });
        });
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        _runner?.Dispose();

        Environment.SetEnvironmentVariable("Workflows__ConnectionString", null);
        Environment.SetEnvironmentVariable("Workflows__DatabaseName", null);
        Environment.SetEnvironmentVariable("Workflows__ApiUrl", null);
    }
}
