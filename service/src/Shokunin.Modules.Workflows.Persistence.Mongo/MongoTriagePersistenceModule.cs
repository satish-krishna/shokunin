using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Persistence.Mongo;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Workflows.Persistence.Mongo;

/// <summary>
/// Wires the Mongo adapter (workflow-core's Mongo persistence, the scoped JObject Bson serializer,
/// the shared <c>IMongoClient</c>/<c>IMongoDatabase</c>, and <c>IEntityStore</c>) plus this module's
/// <see cref="Domain.ITriageDecisionStore"/> against it, for the running host.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this lives here and not inside <c>WorkflowsModule.Register</c>:</b> the task brief for
/// this split (ADR-0021 / persistence-provider-rework Task 5) directs putting the
/// <c>AddMongoPersistence(...)</c> + <c>AddTriageMongoPersistence()</c> calls in
/// <c>Shokunin.Modules.Workflows.WorkflowsModule</c>. That is not buildable: this assembly
/// (<c>Shokunin.Modules.Workflows.Persistence.Mongo</c>) must reference
/// <c>Shokunin.Modules.Workflows</c> for <see cref="Domain.ITriageDecisionStore"/> and
/// <see cref="Domain.TriageDecision"/> (ADR-0021's "the module keeps the port"), so a
/// <c>Shokunin.Modules.Workflows</c> -&gt; <c>Shokunin.Modules.Workflows.Persistence.Mongo</c>
/// project reference the other way would be circular. Instead this assembly carries its own tiny
/// <see cref="IModule"/>, discovered by <c>Shokunin.Host.ModuleDiscovery</c> the exact same way
/// <c>WorkflowsModule</c> is (its assembly name starts with "Shokunin.Modules." and does not end in
/// ".Contracts") -- <c>Shokunin.Host</c> gets a plain <c>ProjectReference</c> to this assembly (so it
/// lands in the host's <c>DependencyContext</c>), and registration order between the two modules
/// does not matter: <c>IServiceCollection</c> registration is declarative, resolved only after
/// <c>WebApplicationBuilder.Build()</c>, by which point every module has run <c>Register</c>.
/// </para>
/// <para>
/// This is Task 5's minimal, Mongo-only host wiring -- it does not select between providers and
/// does not repoint the host to Postgres; provider selection is Task 8.
/// </para>
/// </remarks>
internal sealed class MongoTriagePersistenceModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration["Workflows:ConnectionString"]
            ?? throw new InvalidOperationException("Workflows:ConnectionString is not configured.");
        var databaseName = configuration["Workflows:DatabaseName"] ?? "shokunin";

        // 250ms, not workflow-core's own default poll interval: matches the interval
        // WorkflowsModule.Register used inline before this split (Task 9's TriageWorkflowTests
        // polls a bounded 60s deadline for a workflow parked on a waitFor step to resume).
        services.AddMongoPersistence(connectionString, databaseName, TimeSpan.FromMilliseconds(250));
        services.AddTriageMongoPersistence();
    }
}
