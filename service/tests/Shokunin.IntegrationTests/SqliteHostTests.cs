using System;
using System.IO;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Host;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.Sqlite;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.Sqlite;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Sqlite;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// End-to-end acceptance tests for <see cref="PersistenceProvider.Sqlite"/> in <c>Shokunin.Host</c>:
/// zero Postgres, zero Mongo, zero Keycloak, full single-file SQLite durability across host restarts.
/// </summary>
public sealed class SqliteHostTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"shokunin_sqlite_accept_{Guid.NewGuid():N}");
    private string DbPath => Path.Combine(_directory, "shokunin.db");

    public SqliteHostTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task Host_boots_on_Sqlite_with_local_auth_without_external_databases_or_Keycloak()
    {
        var factory = new SqliteAppFactory(DbPath);
        await factory.InitializeAsync();
        try
        {
            var anonymousClient = factory.CreateClient();
            var live = await anonymousClient.GetAsync("/health/live");
            live.StatusCode.Should().Be(HttpStatusCode.OK);

            using var scope = factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<IEntityStore>().Should().BeOfType<EfEntityStore>();
            scope.ServiceProvider.GetRequiredService<IEntityQuery>().Should().BeOfType<EfEntityQuery>();
            scope.ServiceProvider.GetRequiredService<IDefinitionStore>().Should().BeOfType<SqliteDefinitionStore>();
            scope.ServiceProvider.GetRequiredService<ICommandStore>().Should().BeOfType<SqliteCommandStore>();
            scope.ServiceProvider.GetRequiredService<IEntityLock>().Should().BeOfType<SqliteEntityLock>();

            File.Exists(DbPath).Should().BeTrue();
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task Definitions_entities_commands_and_transitions_survive_full_host_restart_on_Sqlite()
    {
        const string ticketStatechart = """
        {
          "entityType": "ticket",
          "version": 1,
          "initial": "open",
          "states": {
            "open": {
              "on": {
                "start": [ { "to": "in_progress" } ]
              }
            },
            "in_progress": {
              "on": {
                "resolve": [ { "to": "closed" } ]
              }
            },
            "closed": { "terminal": true }
          }
        }
        """;

        const string entityId = "TICKET-SQLITE-1";

        // Host 1: publish definition, create entity, dispatch "start" command.
        var host1 = new SqliteAppFactory(DbPath) { LocalActor = "user:sqlite-dev" };
        await host1.InitializeAsync();
        try
        {
            var client = host1.CreateAuthenticatedClient();

            var publish = await client.PostAsJsonAsync("/v1/definitions", new
            {
                id = "ticket",
                kind = "Statechart",
                text = ticketStatechart,
            });
            publish.StatusCode.Should().Be(HttpStatusCode.Created);

            var create = await client.PostAsJsonAsync("/v1/entities", new
            {
                id = entityId,
                definitionId = "ticket",
                data = new { title = "SQLite persistence" },
            });
            create.StatusCode.Should().Be(HttpStatusCode.Created);

            var cmd = await client.PostAsJsonAsync($"/v1/entities/{entityId}/commands", new
            {
                commandId = "cmd-start-1",
                @event = "start",
                payload = new { },
            });
            cmd.StatusCode.Should().Be(HttpStatusCode.Accepted);
            cmd.Headers.Location!.ToString().Should().Be("/v1/commands/cmd-start-1");
        }
        finally
        {
            await host1.DisposeAsync();
        }

        // Host 2: brand new host against the SAME SQLite file reads persisted definition, entity,
        // and idempotent command receipt, then advances to "closed".
        var host2 = new SqliteAppFactory(DbPath) { LocalActor = "user:sqlite-dev" };
        await host2.InitializeAsync();
        try
        {
            var client = host2.CreateAuthenticatedClient();

            var replay = await client.PostAsJsonAsync($"/v1/entities/{entityId}/commands", new
            {
                commandId = "cmd-start-1",
                @event = "start",
                payload = new { },
            });
            replay.StatusCode.Should().Be(HttpStatusCode.Accepted);

            var resolve = await client.PostAsJsonAsync($"/v1/entities/{entityId}/commands", new
            {
                commandId = "cmd-resolve-1",
                @event = "resolve",
                payload = new { },
            });
            resolve.StatusCode.Should().Be(HttpStatusCode.Accepted);

            var getEntity = await client.GetFromJsonAsync<JsonElement>($"/v1/entities/{entityId}");
            getEntity.GetProperty("state").GetString().Should().Be("closed");
            getEntity.GetProperty("status").GetString().Should().Be("Completed");
            getEntity.GetProperty("seq").GetInt64().Should().Be(2);

            var receipt = await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-resolve-1");
            receipt.GetProperty("status").GetString().Should().Be("applied");
        }
        finally
        {
            await host2.DisposeAsync();
        }
    }
}
