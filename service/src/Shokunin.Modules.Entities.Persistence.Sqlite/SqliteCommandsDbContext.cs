using System;
using Microsoft.EntityFrameworkCore;

namespace Shokunin.Modules.Entities.Persistence.Sqlite;

/// <summary>
/// The Entities module's SQLite commands EF context, against the SAME SQLite database file every
/// other context uses (ADR-0021's one store for all data). Uses its own migrations history table
/// (ADR-0029).
/// </summary>
public class SqliteCommandsDbContext(DbContextOptions<SqliteCommandsDbContext> options) : DbContext(options)
{
    public DbSet<SqliteCommandRow> Commands => Set<SqliteCommandRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SqliteCommandRow>(b =>
        {
            b.ToTable("commands");
            b.HasKey(r => r.CommandId);

            b.Property(r => r.CommandId).HasMaxLength(200).UseCollation("BINARY").IsRequired();
            b.Property(r => r.EntityId).HasMaxLength(200).IsRequired();
            b.Property(r => r.EventType).HasMaxLength(200).IsRequired();
            b.Property(r => r.Fingerprint).HasMaxLength(64).IsRequired();
            b.Property(r => r.PreDispatchSeq).IsRequired();
            b.Property(r => r.Status).HasMaxLength(40).IsRequired();
            b.Property(r => r.Detail).HasMaxLength(2000);
            b.Property(r => r.CreatedUtc).IsRequired();
            b.Property(r => r.ClaimedUtc);
            b.Property(r => r.PayloadJson);
            b.Property(r => r.Actor).HasMaxLength(200);

            b.HasIndex(r => r.EntityId).HasDatabaseName("ix_commands_entity_id");
            b.HasIndex(r => new { r.Status, r.EntityId }).HasDatabaseName("ix_commands_status_entity_id");
        });
    }
}

/// <summary>EF row shape for a command stored in SQLite.</summary>
public class SqliteCommandRow
{
    public string CommandId { get; set; } = string.Empty;
    public string EntityId { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public long PreDispatchSeq { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? ResolvedUtc { get; set; }
    public DateTime? ClaimedUtc { get; set; }
    public string? PayloadJson { get; set; }
    public string? Actor { get; set; }
}

/// <summary>Migration coordinates every SQLite Commands call site must agree on.</summary>
public static class SqliteCommandsSchema
{
    public const string HistoryTable = "__ef_history_commands";
    public const string MigrationsAssembly = "Shokunin.Modules.Entities.Persistence.Sqlite";
}
