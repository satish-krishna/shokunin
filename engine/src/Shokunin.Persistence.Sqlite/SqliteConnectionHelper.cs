using System;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Shokunin.Persistence.Sqlite;

/// <summary>
/// Normalizes SQLite connection strings (accepting either a full connection string such as
/// <c>Data Source=/path/to/shokunin.db</c> or a raw file path), ensures parent directories exist
/// for file-backed databases, and configures WAL mode and busy timeouts on opened connections.
/// </summary>
public static class SqliteConnectionHelper
{
    public const int DefaultBusyTimeoutMs = 10_000;
    public const int DefaultCommandTimeoutSeconds = 30;

    /// <summary>
    /// Normalizes <paramref name="connectionStringOrPath"/> into a valid SQLite connection string
    /// with a default command timeout and creates any missing parent directory for file-backed stores.
    /// </summary>
    public static string NormalizeConnectionString(string connectionStringOrPath)
    {
        if (string.IsNullOrWhiteSpace(connectionStringOrPath))
        {
            throw new ArgumentException("SQLite connection string or file path is required.", nameof(connectionStringOrPath));
        }

        var trimmed = connectionStringOrPath.Trim();
        var builder = trimmed.Contains('=', StringComparison.Ordinal)
            ? new SqliteConnectionStringBuilder(trimmed)
            : new SqliteConnectionStringBuilder { DataSource = trimmed };

        if (string.IsNullOrWhiteSpace(builder.DataSource))
        {
            throw new ArgumentException("SQLite connection string must specify a non-empty Data Source.", nameof(connectionStringOrPath));
        }

        if (builder.DefaultTimeout == 30 && !trimmed.Contains("Default Timeout", StringComparison.OrdinalIgnoreCase))
        {
            builder.DefaultTimeout = DefaultCommandTimeoutSeconds;
        }

        EnsureParentDirectoryExists(builder);
        return builder.ConnectionString;
    }

    internal static bool IsMemoryDatabase(SqliteConnectionStringBuilder builder) =>
        builder.Mode == SqliteOpenMode.Memory
        || string.Equals(builder.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase);

    internal static void EnsureParentDirectoryExists(SqliteConnectionStringBuilder builder)
    {
        if (IsMemoryDatabase(builder) || builder.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var fullPath = Path.GetFullPath(builder.DataSource);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
}

/// <summary>
/// Applies WAL journal mode (for file-backed databases), foreign key enforcement, and a generous
/// <c>busy_timeout</c> whenever EF Core opens a SQLite connection so concurrent WorkflowCore polling
/// and HTTP command writes cooperate without spurious <c>SQLITE_BUSY</c> failures.
/// </summary>
public sealed class SqlitePragmaConnectionInterceptor : DbConnectionInterceptor
{
    public static SqlitePragmaConnectionInterceptor Instance { get; } = new();

    private SqlitePragmaConnectionInterceptor()
    {
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ApplyPragmas(connection);
        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await ApplyPragmasAsync(connection, cancellationToken).ConfigureAwait(false);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken).ConfigureAwait(false);
    }

    private static string BuildPragmaSql(DbConnection connection)
    {
        var isMemory = false;
        if (!string.IsNullOrWhiteSpace(connection.ConnectionString))
        {
            var builder = new SqliteConnectionStringBuilder(connection.ConnectionString);
            isMemory = SqliteConnectionHelper.IsMemoryDatabase(builder);
        }

        return isMemory
            ? $"PRAGMA foreign_keys = ON; PRAGMA busy_timeout = {SqliteConnectionHelper.DefaultBusyTimeoutMs};"
            : $"PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = {SqliteConnectionHelper.DefaultBusyTimeoutMs};";
    }

    private static void ApplyPragmas(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = BuildPragmaSql(connection);
        command.ExecuteNonQuery();
    }

    private static async Task ApplyPragmasAsync(DbConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = BuildPragmaSql(connection);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
