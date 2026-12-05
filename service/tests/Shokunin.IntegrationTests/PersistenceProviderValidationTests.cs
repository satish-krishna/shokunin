using System;
using System.IO;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shokunin.Host;
using Shokunin.Locking.Mongo;
using Shokunin.Locking.Postgres;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.FileSystem;
using Shokunin.Modules.Definitions.Persistence.Mongo;
using Shokunin.Modules.Definitions.Persistence.Postgres;
using Shokunin.Modules.Definitions.Persistence.Sqlite;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.FileSystem;
using Shokunin.Modules.Entities.Persistence.Mongo;
using Shokunin.Modules.Entities.Persistence.Postgres;
using Shokunin.Modules.Entities.Persistence.Sqlite;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.FileSystem;
using Shokunin.Persistence.Mongo;
using Shokunin.Persistence.Postgres;
using Shokunin.Persistence.Sqlite;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Proves registration-time and build-time enforcement of ADR-0021's one-store-per-instance
/// invariant on <see cref="IServiceCollection"/> across Postgres, Mongo, and FileSystem adapters.
/// Pure in-process DI graph assertions -- requires no database container.
/// </summary>
public sealed class PersistenceProviderValidationTests
{
    private const string DummyPostgresCs = "Host=localhost;Database=shokunin_test;Username=postgres;Password=postgres";
    private const string DummyMongoCs = "mongodb://localhost:27017";

    [Fact]
    public void Same_provider_registrations_compose_and_pass_build_time_validation_for_Postgres()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(DummyPostgresCs);
        services.AddDefinitionsPostgresPersistence(DummyPostgresCs);
        services.AddEntitiesPostgresPersistence(DummyPostgresCs);
        services.AddPostgresLocking(DummyPostgresCs);

        var act = () => services.ValidatePersistenceRegistrations(requireProvider: true);

        act.Should().NotThrow();
    }

    [Fact]
    public void Same_provider_registrations_compose_and_pass_build_time_validation_for_Mongo()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMongoPersistence(DummyMongoCs, "shokunin_test");
        services.AddDefinitionsMongoPersistence();
        services.AddEntitiesMongoPersistence();
        services.AddMongoLocking(DummyMongoCs, "shokunin_test");

        var act = () => services.ValidatePersistenceRegistrations(requireProvider: true);

        act.Should().NotThrow();
    }

    [Fact]
    public void Same_provider_registrations_compose_and_pass_build_time_validation_for_FileSystem()
    {
        var root = Path.Combine(Path.GetTempPath(), $"shokunin_di_fs_{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFileSystemPersistence(
            entitiesDirectory: Path.Combine(root, "entities"),
            definitionsDirectory: Path.Combine(root, "definitions"),
            pollInterval: TimeSpan.FromMilliseconds(100));
        services.AddDefinitionsFileSystemPersistence(Path.Combine(root, "definitions"));
        services.AddEntitiesFileSystemPersistence(Path.Combine(root, "commands"));

        var factory = new ValidatingPersistenceServiceProviderFactory(
            new DefaultServiceProviderFactory(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true,
            }),
            requireProvider: true);

        using var provider = (ServiceProvider)factory.CreateServiceProvider(factory.CreateBuilder(services));

        provider.GetRequiredService<IEntityStore>().Should().BeOfType<FileSystemEntityStore>();
        provider.GetRequiredService<IDefinitionStore>().Should().BeOfType<FileSystemDefinitionStore>();
        provider.GetRequiredService<ICommandStore>().Should().BeOfType<FileSystemCommandStore>();
    }

    [Fact]
    public void Mixing_Postgres_and_Mongo_persistence_throws_at_registration_time()
    {
        var services = new ServiceCollection();
        services.AddPostgresPersistence(DummyPostgresCs);

        var act = () => services.AddMongoPersistence(DummyMongoCs, "shokunin_test");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Mongo*Postgres*");
    }

    [Fact]
    public void Mixing_Postgres_persistence_and_Mongo_module_store_throws_at_registration_time()
    {
        var services = new ServiceCollection();
        services.AddPostgresPersistence(DummyPostgresCs);

        var act = () => services.AddDefinitionsMongoPersistence();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Mongo*Postgres*");
    }

    [Fact]
    public void Mixing_Mongo_persistence_and_Postgres_module_store_throws_at_registration_time()
    {
        // Closes the ADR-0021 note where a Postgres module store previously composed alongside
        // AddMongoPersistence without failing because Postgres module stores register their own DbContext.
        var services = new ServiceCollection();
        services.AddMongoPersistence(DummyMongoCs, "shokunin_test");

        var act = () => services.AddDefinitionsPostgresPersistence(DummyPostgresCs);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Postgres*Mongo*");
    }

    [Fact]
    public void Mixing_Postgres_persistence_and_Mongo_locking_throws_at_registration_time()
    {
        var services = new ServiceCollection();
        services.AddPostgresPersistence(DummyPostgresCs);

        var act = () => services.AddMongoLocking(DummyMongoCs, "shokunin_test");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Mongo*Postgres*");
    }

    [Fact]
    public void Mixing_Postgres_and_FileSystem_throws_at_registration_time()
    {
        var services = new ServiceCollection();
        services.AddPostgresPersistence(DummyPostgresCs);

        var act = () => services.AddFileSystemEntityPersistence(Path.GetTempPath());

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*FileSystem*Postgres*");
    }

    [Fact]
    public void Build_time_validation_rejects_missing_provider_when_required()
    {
        var services = new ServiceCollection();
        var factory = new ValidatingPersistenceServiceProviderFactory(
            new DefaultServiceProviderFactory(),
            requireProvider: true);

        var act = () => factory.CreateServiceProvider(factory.CreateBuilder(services));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*No persistence provider*");
    }

    [Fact]
    public void Build_time_validation_rejects_duplicate_registration_for_a_single_instance_port()
    {
        var root = Path.Combine(Path.GetTempPath(), $"shokunin_di_dup_{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddFileSystemEntityPersistence(Path.Combine(root, "one"));
        services.AddFileSystemEntityPersistence(Path.Combine(root, "two"));

        var factory = new ValidatingPersistenceServiceProviderFactory(
            new DefaultServiceProviderFactory(),
            requireProvider: true);

        var act = () => factory.CreateServiceProvider(factory.CreateBuilder(services));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Multiple registrations*IEntityStore*");
    }

    [Fact]
    public void Build_time_validation_rejects_manually_registered_conflicting_provider_store()
    {
        var services = new ServiceCollection();
        services.AddFileSystemEntityPersistence(Path.GetTempPath());
        // Simulate bypassing AddMongoPersistence and manually registering a Mongo store over a FileSystem host.
        services.AddSingleton<IDefinitionStore, MongoDefinitionStore>();

        var factory = new ValidatingPersistenceServiceProviderFactory(
            new DefaultServiceProviderFactory(),
            requireProvider: true,
            typeof(IDefinitionStore));

        var act = () => factory.CreateServiceProvider(factory.CreateBuilder(services));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*MongoDefinitionStore*FileSystem*");
    }

    [Fact]
    public void Build_time_validation_rejects_multiple_manual_provider_markers()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new PersistenceProviderRegistration(PersistenceProviderNames.Postgres));
        services.AddSingleton(new PersistenceProviderRegistration(PersistenceProviderNames.Mongo));

        var act = () => services.ValidatePersistenceRegistrations(requireProvider: true);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Multiple persistence providers*Mongo*Postgres*");
    }

    [Fact]
    public void HostComposition_Build_rejects_duplicate_entity_store_registered_after_ConfigureServices()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Security:Authority"] = "http://localhost:8080/realms/shokunin";
        builder.Configuration["Security:Audience"] = "shokunin-api";
        builder.Configuration["Workflows:ConnectionString"] = DummyPostgresCs;

        HostComposition.ConfigureServices(
            builder,
            new PersistenceSelection(PersistenceProvider.Postgres, DummyPostgresCs, null));

        // Simulate a rogue registration added after ConfigureServices.
        builder.Services.AddSingleton<IEntityStore>(_ => new FileSystemEntityStore(Path.GetTempPath()));

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Multiple registrations*IEntityStore*");
    }

    [Fact]
    public void Same_provider_registrations_compose_and_pass_build_time_validation_for_Sqlite()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"shokunin_di_sqlite_{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSqlitePersistence(dbPath, pollInterval: TimeSpan.FromMilliseconds(100));
        services.AddDefinitionsSqlitePersistence(dbPath);
        services.AddEntitiesSqlitePersistence(dbPath);

        var factory = new ValidatingPersistenceServiceProviderFactory(
            new DefaultServiceProviderFactory(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true,
            }),
            requireProvider: true);

        using var provider = (ServiceProvider)factory.CreateServiceProvider(factory.CreateBuilder(services));
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IEntityStore>().Should().BeOfType<EfEntityStore>();
        scope.ServiceProvider.GetRequiredService<IDefinitionStore>().Should().BeOfType<SqliteDefinitionStore>();
        scope.ServiceProvider.GetRequiredService<ICommandStore>().Should().BeOfType<SqliteCommandStore>();
    }

    [Fact]
    public void Mixing_Sqlite_and_Postgres_persistence_throws_at_registration_time()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"shokunin_di_mix_{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddSqlitePersistence(dbPath);

        var act = () => services.AddDefinitionsPostgresPersistence(DummyPostgresCs);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Cannot register persistence provider 'Postgres'*'Sqlite'*");
    }

    [Fact]
    public void Mixing_Sqlite_and_FileSystem_persistence_throws_at_registration_time()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"shokunin_di_mix_fs_{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddSqlitePersistence(dbPath);

        var act = () => services.AddDefinitionsFileSystemPersistence(Path.GetTempPath());

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Cannot register persistence provider 'FileSystem'*'Sqlite'*");
    }
}
