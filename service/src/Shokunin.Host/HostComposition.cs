using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Shokunin.Auth.Jwt;
using Shokunin.Auth.LocalToken;
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.Hosting.Persistence.FileSystem;
using Shokunin.Hosting.Persistence.Mongo;
using Shokunin.Hosting.Persistence.Postgres;
using Shokunin.Hosting.Persistence.Sqlite;

namespace Shokunin.Host;

/// <summary>The store this deployment's data, schema, and locks live in.</summary>
public enum PersistenceProvider
{
    Postgres,
    Mongo,
    FileSystem,
    Sqlite,
}

/// <summary>
/// The ONE persistence provider a process composes, together with everything that provider needs in
/// order to be wired (ADR-0021). <paramref name="ConnectionString"/> holds the database connection
/// string for Postgres/Mongo/SQLite (or database file path for SQLite) or the root storage directory
/// for FileSystem (containing <c>entities</c>, <c>definitions</c>, and <c>commands</c> folders).
/// <paramref name="DatabaseName"/> is required by Mongo and unused by Postgres, FileSystem, and
/// SQLite.
/// </summary>
public sealed record PersistenceSelection(
    PersistenceProvider Provider, string ConnectionString, string? DatabaseName);

/// <summary>
/// Reference composition root for the in-repo <c>Shokunin.Host</c> executable, built directly on the
/// published <c>Shokunin.Hosting.AspNetCore</c>, <c>Shokunin.Hosting.Persistence.*</c>, and
/// <c>Shokunin.Auth.*</c> packages.
/// </summary>
public static class HostComposition
{
    public const string DefaultFileSystemStoreDirectoryName = ".shokunin";

    /// <summary>
    /// Resolves the root storage directory for the FileSystem persistence provider: uses
    /// <c>Workflows:ConnectionString</c> when configured, otherwise defaults to
    /// <c>&lt;UserProfile&gt;/.shokunin</c>.
    /// </summary>
    public static string ResolveFileSystemStorePath(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var configured = configuration["Workflows:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            throw new InvalidOperationException(
                "Workflows:ConnectionString is not configured and the user profile directory could not be resolved.");
        }

        return Path.Combine(userProfile, DefaultFileSystemStoreDirectoryName);
    }

    public static void ConfigureServices(WebApplicationBuilder builder, PersistenceSelection selection)
    {
        builder.AddShokuninWeb(shokunin =>
        {
            ConfigurePersistence(shokunin, selection);
            ConfigureSecurity(shokunin, builder);
            ModuleDiscovery.RegisterExtraTestModules(shokunin);
        });
    }

    public static Task InitializeSchema(WebApplication app, PersistenceSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return app.InitializeShokuninSchemaAsync();
    }

    public static void ConfigurePipeline(WebApplication app) => app.UseShokuninHost();

    private static void ConfigurePersistence(IShokuninWebBuilder shokunin, PersistenceSelection selection)
    {
        switch (selection.Provider)
        {
            case PersistenceProvider.Postgres:
                shokunin.UsePostgresPersistence(selection.ConnectionString);
                return;

            case PersistenceProvider.Mongo:
                shokunin.UseMongoPersistence(selection.ConnectionString, selection.DatabaseName ?? string.Empty);
                return;

            case PersistenceProvider.FileSystem:
                shokunin.UseFileSystemPersistence(selection.ConnectionString);
                return;

            case PersistenceProvider.Sqlite:
                shokunin.UseSqlitePersistence(selection.ConnectionString);
                return;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(selection),
                    selection.Provider,
                    $"Unsupported persistence provider '{selection.Provider}'.");
        }
    }

    private static void ConfigureSecurity(IShokuninWebBuilder shokunin, WebApplicationBuilder builder)
    {
        var securitySection = builder.Configuration.GetSection("Security");
        var modeValue = securitySection["Mode"];

        if (string.IsNullOrWhiteSpace(modeValue)
            || string.Equals(modeValue, ShokuninJwtAuthExtensions.DefaultModeValue, StringComparison.OrdinalIgnoreCase))
        {
            shokunin.UseJwtAuth(securitySection);
            return;
        }

        if (string.Equals(modeValue, LocalTokenDefaults.LocalModeValue, StringComparison.OrdinalIgnoreCase))
        {
            shokunin.UseLocalTokenAuth(securitySection);
            return;
        }

        throw new InvalidOperationException(
            $"Unsupported Security:Mode '{modeValue}'. Expected '{ShokuninJwtAuthExtensions.DefaultModeValue}' or '{LocalTokenDefaults.LocalModeValue}'.");
    }
}
