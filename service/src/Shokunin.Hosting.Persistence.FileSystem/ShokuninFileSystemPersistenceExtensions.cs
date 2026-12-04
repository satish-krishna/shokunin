using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Hosting;
using Shokunin.Modules.Definitions.Persistence.FileSystem;
using Shokunin.Modules.Entities.Persistence.FileSystem;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.FileSystem;

namespace Shokunin.Hosting.Persistence.FileSystem;

/// <summary>
/// Extension methods wiring the complete folder-backed FileSystem persistence stack (entities,
/// definitions, commands, in-process locking, and WorkflowCore in-memory execution with
/// <c>ActivityStartupRecovery</c>) onto <see cref="IShokuninBuilder"/>.
/// </summary>
public static class ShokuninFileSystemPersistenceExtensions
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);

    public static TBuilder UseFileSystemPersistence<TBuilder>(
        this TBuilder builder,
        string rootDirectory,
        TimeSpan? pollInterval = null)
        where TBuilder : IShokuninBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        var root = FileSystemPathGuard.NormalizeRoot(rootDirectory);
        var services = builder.Services;

        // Leave definitionsDirectory null here: DefinitionsModule registers CatalogDefinitionTextResolver
        // over IDefinitionStore, which AddDefinitionsFileSystemPersistence backs with <root>/definitions.
        services.AddFileSystemPersistence(
            entitiesDirectory: Path.Combine(root, "entities"),
            definitionsDirectory: null,
            pollInterval: pollInterval ?? DefaultPollInterval);
        services.AddDefinitionsFileSystemPersistence(Path.Combine(root, "definitions"));
        services.AddEntitiesFileSystemPersistence(Path.Combine(root, "commands"));
        services.AddSingleton<ISchemaBootstrapCoordinator, DirectSchemaBootstrapCoordinator>();

        return builder;
    }
}
