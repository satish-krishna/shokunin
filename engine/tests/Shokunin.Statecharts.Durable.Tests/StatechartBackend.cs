using System;
using System.Threading;
using System.Threading.Tasks;
using EphemeralMongo;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Npgsql;
using Shokunin.Locking.Mongo;
using Shokunin.Locking.Postgres;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Mongo;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// One isolated database on one provider, plus the registration and schema calls that differ between
/// them. This is the seam that lets a durable-runtime test run against Postgres AND Mongo without
/// naming either.
/// </summary>
/// <remarks>
/// <para>
/// This suite proved the durable statechart runtime on Postgres only, for the engine's entire life,
/// which is exactly how <c>TransitionWorkflow</c> came to declare <c>DataType = typeof(StateEventInput)</c>
/// -- a POCO the Mongo adapter's amended <c>WorkflowInstance.Data</c> serializer rejects outright --
/// and fail EVERY dispatch on Mongo without a single test noticing (ADR-0032). EF stores that member
/// as a JSON blob Json.NET round-trips natively, so a POCO passes silently there. Slice 2 found it at
/// the HTTP surface; this seam is what lets the runtime itself be exercised on both.
/// </para>
/// <para>
/// The three things that actually differ per provider are the three things this abstracts: how an
/// isolated database is minted, which persistence and locking registrations to call, and how schema
/// is created. Everything else in a durable test -- catalog, binder, step registration, launcher --
/// is provider-agnostic already and stays written once.
/// </para>
/// </remarks>
public interface IStatechartBackend
{
    /// <summary>Provider name, for test output and failure messages.</summary>
    string Name { get; }

    /// <summary>Registers workflow-core persistence plus this repo's entity store for the isolated database.</summary>
    void AddPersistence(IServiceCollection services, TimeSpan pollInterval);

    /// <summary>
    /// Registers the per-entity lock and workflow-core's host lock. Separate from
    /// <see cref="AddPersistence"/> because only the dispatcher-driven tests need it.
    /// </summary>
    void AddLocking(IServiceCollection services);

    /// <summary>
    /// Creates schema through the provider's own <c>ISchemaInitializer</c> (ADR-0029) -- EF migrations
    /// on Postgres, index creation on Mongo -- never <c>EnsureCreated</c>.
    /// </summary>
    Task InitializeSchema(IServiceProvider provider);

    /// <summary>
    /// An entity store bound straight to the isolated database, owing nothing to any DI container or
    /// running host. Crash-recovery tests need to read the entity with NO host alive at all, to prove
    /// the atomic write-plus-log already landed independently of workflow-core's own pointer
    /// persistence.
    /// </summary>
    IEntityStore OpenStandaloneStore();
}

/// <summary>A freshly minted Postgres database on the shared container.</summary>
public sealed class PostgresBackend : IStatechartBackend
{
    private readonly string _connectionString;

    public PostgresBackend(PostgresFixture fixture) =>
        _connectionString = TestDb.NewIsolatedConnectionString(fixture.ConnectionString);

    public string Name => "postgres";

    public void AddPersistence(IServiceCollection services, TimeSpan pollInterval) =>
        services.AddPostgresPersistence(_connectionString, pollInterval: pollInterval);

    public void AddLocking(IServiceCollection services) =>
        services.AddPostgresLocking(_connectionString);

    public IEntityStore OpenStandaloneStore()
    {
        var options = new DbContextOptionsBuilder<StatechartDbContext>().UseNpgsql(_connectionString).Options;
        return new EfEntityStore(new StatechartDbContext(options), new NpgsqlUniqueViolationClassifier());
    }

    public async Task InitializeSchema(IServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StatechartDbContext>();
        await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
            .Initialize(CancellationToken.None);
    }
}

/// <summary>
/// A freshly named database on the shared ephemeral mongod. No create step: Mongo materializes a
/// database on first write, so a unique name is the whole of the isolation.
/// </summary>
public sealed class MongoBackend : IStatechartBackend
{
    private readonly string _connectionString;
    private readonly string _databaseName;

    public MongoBackend(MongoFixture fixture)
    {
        _connectionString = fixture.ConnectionString;
        _databaseName = "sd" + Guid.NewGuid().ToString("N");
    }

    public string Name => "mongo";

    public void AddPersistence(IServiceCollection services, TimeSpan pollInterval) =>
        services.AddMongoPersistence(_connectionString, _databaseName, pollInterval: pollInterval);

    public void AddLocking(IServiceCollection services) =>
        services.AddMongoLocking(_connectionString, _databaseName);

    public IEntityStore OpenStandaloneStore() =>
        new MongoEntityStore(new MongoClient(_connectionString).GetDatabase(_databaseName));

    public async Task InitializeSchema(IServiceProvider provider)
    {
        // The unique index on entities.entityId is a CORRECTNESS dependency here, not an
        // optimization: EntityDocument deliberately carries no member named Id, so _id's implicit
        // uniqueness does not arbitrate a duplicate create and MongoEntityStore.Create's
        // DuplicateKey catch fires on this index instead (ADR-0032).
        var database = provider.GetRequiredService<IMongoDatabase>();
        await new MongoStatechartSchemaInitializer(database).Initialize(CancellationToken.None);
    }
}

/// <summary>
/// Stands up a real ephemeral single-node-replica-set mongod for the lifetime of the test class that
/// consumes it. Deliberate duplicate of the EphemeralMongo fixture pattern the sibling test projects
/// use, per the persistence-provider-rework fixture ruling that a little duplication here is fine.
/// </summary>
public sealed class MongoFixture : IAsyncLifetime
{
    private IMongoRunner? _runner;

    public string ConnectionString =>
        _runner?.ConnectionString
        ?? throw new InvalidOperationException("MongoFixture has not been initialized. Call InitializeAsync first.");

    public async Task InitializeAsync() =>
        _runner = await MongoRunner.RunAsync(new MongoRunnerOptions { UseSingleNodeReplicaSet = true });

    public Task DisposeAsync()
    {
        _runner?.Dispose();
        return Task.CompletedTask;
    }
}
