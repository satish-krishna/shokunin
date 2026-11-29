using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// Task 7 of the statechart plan-3 slice: closes ADR-0022's (b) gap. A genuinely CONCURRENT duplicate
/// <see cref="IEntityStore.Create"/> for the SAME id -- both callers observing "no row" before either
/// insert lands -- must map to <see cref="ConcurrencyException"/> on Postgres, exactly like the
/// sequential-duplicate path already does (and like <c>MongoEntityStore.Create</c>'s own duplicate-key
/// mapping). Absent the provider-supplied <c>IUniqueViolationClassifier</c>, the loser's unique-key
/// violation surfaces as a raw <see cref="Microsoft.EntityFrameworkCore.DbUpdateException"/> straight
/// through the port -- the RED this test forces via a <see cref="Barrier"/> released just before both
/// threads call <c>Create</c>, so neither's pre-check can observe the other's row.
/// </summary>
public class ConcurrentCreateTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public ConcurrentCreateTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Two_concurrent_creates_of_the_same_id_map_to_ConcurrencyException_on_postgres()
    {
        var services = new ServiceCollection();
        services.AddPostgresPersistence(_fixture.ConnectionString);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        using (var schemaScope = provider.CreateScope())
        {
            var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
            await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        var barrier = new Barrier(2);

        Task<Exception?> RaceCreate() => Task.Run(() =>
        {
            using var scope = provider.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();

            barrier.SignalAndWait(TimeSpan.FromSeconds(20));
            try
            {
                store.Create(new EntityInstance
                {
                    Id = "dup",
                    EntityType = "feature",
                    DefinitionId = "test-def",
                    DefinitionVersion = 1,
                    State = "build",
                    Status = EntityStatus.InProgress,
                    Data = new JsonObject(),
                    Seq = 0,
                    CreatedUtc = DateTime.UtcNow,
                });
                return (Exception?)null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        });

        var taskA = RaceCreate();
        var taskB = RaceCreate();
        var results = await Task.WhenAll(taskA, taskB);

        // Exactly one Create succeeded (null exception); the other threw ConcurrencyException --
        // NOT a raw DbUpdateException, which is what surfaces here absent the classifier (the RED
        // state this test was written to force).
        results.Should().ContainSingle(ex => ex == null);
        var loserException = results.Should().ContainSingle(ex => ex != null).Which;
        loserException.Should().BeOfType<ConcurrencyException>();
    }
}
