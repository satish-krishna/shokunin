using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.FileSystem;

namespace Shokunin.Modules.Entities.Persistence.FileSystem;

/// <summary>
/// DI registration entry point for the folder-backed <see cref="ICommandStore"/>. Wired explicitly
/// at the composition root (ADR-0021), never via auto-discovered <c>IModule</c>.
/// </summary>
public static class EntitiesFileSystemRegistration
{
    public static IServiceCollection AddEntitiesFileSystemPersistence(
        this IServiceCollection services,
        string commandsDirectory)
    {
        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.FileSystem, typeof(ICommandStore));

        var normalized = FileSystemPathGuard.NormalizeRoot(commandsDirectory);

        services.AddSingleton<ICommandStore>(_ => new FileSystemCommandStore(normalized));
        services.AddScoped<ISchemaInitializer>(_ => new FileSystemDirectoryInitializer(normalized));

        return services;
    }
}
