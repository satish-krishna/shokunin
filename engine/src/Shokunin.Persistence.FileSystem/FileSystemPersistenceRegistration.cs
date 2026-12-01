using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Persistence.Abstractions;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.FileSystem;

/// <summary>
/// DI registration entry points for folder-backed entity persistence and engine-level definition
/// text resolution.
/// </summary>
public static class FileSystemPersistenceRegistration
{
    /// <summary>
    /// Registers <see cref="FileSystemEntityStore"/> as <see cref="IEntityStore"/>,
    /// <see cref="FileSystemEntityQuery"/> as <see cref="IEntityQuery"/>, and an
    /// <see cref="ISchemaInitializer"/> that ensures <paramref name="entitiesDirectory"/> exists.
    /// </summary>
    public static IServiceCollection AddFileSystemEntityPersistence(
        this IServiceCollection services,
        string entitiesDirectory)
    {
        services.EnsureSinglePersistenceProvider(
            PersistenceProviderNames.FileSystem,
            typeof(IEntityStore),
            typeof(IEntityQuery));

        var normalized = FileSystemPathGuard.NormalizeRoot(entitiesDirectory);
        services.AddSingleton(_ => new FileSystemEntityStore(normalized));
        services.AddSingleton<IEntityStore>(sp => sp.GetRequiredService<FileSystemEntityStore>());
        services.AddSingleton<IEntityQuery>(sp => new FileSystemEntityQuery(sp.GetRequiredService<FileSystemEntityStore>()));
        services.AddScoped<ISchemaInitializer>(_ => new FileSystemDirectoryInitializer(normalized));
        return services;
    }

    /// <summary>
    /// Registers <see cref="FileSystemDefinitionTextResolver"/> as <see cref="IDefinitionTextResolver"/>
    /// reading <c>&lt;definitionsDirectory&gt;/&lt;definitionId&gt;/v&lt;version&gt;.json</c>.
    /// </summary>
    public static IServiceCollection AddFileSystemDefinitionTextResolver(
        this IServiceCollection services,
        string definitionsDirectory)
    {
        services.EnsureSinglePersistenceProvider(
            PersistenceProviderNames.FileSystem,
            typeof(IDefinitionTextResolver));

        var normalized = FileSystemPathGuard.NormalizeRoot(definitionsDirectory);
        services.AddSingleton<IDefinitionTextResolver>(_ => new FileSystemDefinitionTextResolver(normalized));
        return services;
    }
}

/// <summary>Ensures a file-system store root directory exists during host schema initialization.</summary>
public sealed class FileSystemDirectoryInitializer(string rootDirectory) : ISchemaInitializer
{
    public Task Initialize(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(FileSystemPathGuard.NormalizeRoot(rootDirectory));
        return Task.CompletedTask;
    }
}
