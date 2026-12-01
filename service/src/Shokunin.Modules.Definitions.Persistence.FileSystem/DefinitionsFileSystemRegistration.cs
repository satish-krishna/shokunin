using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.FileSystem;

namespace Shokunin.Modules.Definitions.Persistence.FileSystem;

/// <summary>
/// DI registration entry point for the folder-backed <see cref="IDefinitionStore"/>. Wired
/// explicitly at the composition root (ADR-0021), never via auto-discovered <c>IModule</c>.
/// </summary>
public static class DefinitionsFileSystemRegistration
{
    public static IServiceCollection AddDefinitionsFileSystemPersistence(
        this IServiceCollection services,
        string definitionsDirectory)
    {
        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.FileSystem, typeof(IDefinitionStore));

        var normalized = FileSystemPathGuard.NormalizeRoot(definitionsDirectory);

        services.AddSingleton<IDefinitionStore>(sp =>
            new FileSystemDefinitionStore(normalized, sp.GetRequiredService<ILogger<FileSystemDefinitionStore>>()));

        services.AddScoped<ISchemaInitializer>(_ => new FileSystemDirectoryInitializer(normalized));

        return services;
    }
}
