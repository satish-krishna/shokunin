using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Entities.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The model-drift gate on the Entities module's own context -- the fourth context this repo
/// owns. The primary key on CommandId is the idempotency arbiter and ix_commands_entity_id is a real
/// index, and both are exactly the kind of change EF emits no SQL for, so a migration that omits them
/// would leave the suite green and the constraint absent.</summary>
public class CommandsModelDriftTests
{
    [Fact]
    public void CommandsDbContext_model_matches_its_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<CommandsDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_model_drift;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(CommandsSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(CommandsSchema.HistoryTable);
                })
            .Options;

        using var db = new CommandsDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }
}
