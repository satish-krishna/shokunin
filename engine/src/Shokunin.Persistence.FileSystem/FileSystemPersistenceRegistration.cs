using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Persistence.Abstractions;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;

namespace Shokunin.Persistence.FileSystem;

/// <summary>
/// DI registration entry points for folder-backed entity persistence, in-process locking, engine-level
/// definition text resolution, and the single-process Workflows (in-memory) + FileSystem stack.
/// </summary>
public static class FileSystemPersistenceRegistration
{
    /// <summary>
    /// Wires the complete single-process Workflows + FileSystem stack for local or desktop apps:
    /// <list type="bullet">
    ///   <item><description>WorkflowCore with its built-in in-memory <c>MemoryPersistenceProvider</c> and <c>SingleNodeLockProvider</c> (with optional <paramref name="pollInterval"/>).</description></item>
    ///   <item><description><see cref="FileSystemEntityStore"/> (<see cref="IEntityStore"/>) and <see cref="FileSystemEntityQuery"/> (<see cref="IEntityQuery"/>) storing one JSON file per entity under <paramref name="entitiesDirectory"/>.</description></item>
    ///   <item><description><see cref="InProcessEntityLock"/> (<see cref="IEntityLock"/>) for per-entity mutual exclusion within the process.</description></item>
    ///   <item><description>Optionally <see cref="FileSystemDefinitionTextResolver"/> (<see cref="IDefinitionTextResolver"/>) when <paramref name="definitionsDirectory"/> is supplied. Leave <paramref name="definitionsDirectory"/> <see langword="null"/> when composing with <c>DefinitionsModule</c> + <c>AddDefinitionsFileSystemPersistence</c> (which registers its own resolver).</description></item>
    /// </list>
    /// Entities and definitions survive restarts as Git-friendly JSON files on disk; in-flight
    /// WorkflowCore executions and timers live in memory for the lifetime of the process.
    /// </summary>
    public static IServiceCollection AddFileSystemPersistence(
        this IServiceCollection services,
        string entitiesDirectory,
        string? definitionsDirectory = null,
        TimeSpan? pollInterval = null)
    {
        services.AddFileSystemEntityPersistence(entitiesDirectory);
        services.AddFileSystemLocking();

        if (!string.IsNullOrWhiteSpace(definitionsDirectory))
        {
            services.AddFileSystemDefinitionTextResolver(definitionsDirectory);
        }

        services.AddWorkflow(options =>
        {
            if (pollInterval.HasValue)
            {
                options.UsePollInterval(pollInterval.Value);
            }
        });

        return services;
    }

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
    /// Registers <see cref="InProcessEntityLock"/> as <see cref="IEntityLock"/> for single-process
    /// mutual exclusion alongside FileSystem persistence.
    /// </summary>
    public static IServiceCollection AddFileSystemLocking(this IServiceCollection services)
    {
        services.EnsureSinglePersistenceProvider(
            PersistenceProviderNames.FileSystem,
            typeof(IEntityLock));

        services.AddSingleton<IEntityLock, InProcessEntityLock>();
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
