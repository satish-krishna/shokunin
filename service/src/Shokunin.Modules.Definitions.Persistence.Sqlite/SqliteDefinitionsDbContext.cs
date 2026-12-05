using System;
using Microsoft.EntityFrameworkCore;

namespace Shokunin.Modules.Definitions.Persistence.Sqlite;

/// <summary>
/// The Definitions catalog's SQLite EF context, against the SAME SQLite database file every other
/// context uses (ADR-0021's one store for all data). Uses its own migrations history table
/// (ADR-0029).
/// </summary>
public class SqliteDefinitionsDbContext(DbContextOptions<SqliteDefinitionsDbContext> options) : DbContext(options)
{
    public DbSet<SqliteDefinitionRow> Definitions => Set<SqliteDefinitionRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SqliteDefinitionRow>(b =>
        {
            b.ToTable("definitions");
            b.HasKey(r => new { r.Id, r.Version });

            // BINARY is SQLite's byte-order collation, matching Postgres COLLATE "C" and Mongo's
            // binary string order so keyset paging agrees across every provider.
            b.Property(r => r.Id).HasMaxLength(200).UseCollation("BINARY").IsRequired();
            b.Property(r => r.Version).IsRequired();
            b.Property(r => r.Kind).HasMaxLength(40).IsRequired();
            b.Property(r => r.Text).IsRequired();
            b.Property(r => r.ContentHash).HasMaxLength(64).IsRequired();
            b.Property(r => r.Status).HasMaxLength(40).IsRequired();
            b.Property(r => r.CreatedUtc).IsRequired();
            b.Property(r => r.CreatedBy).HasMaxLength(200);
        });
    }
}

/// <summary>EF row shape for a catalog entry stored in SQLite.</summary>
public class SqliteDefinitionRow
{
    public string Id { get; set; } = string.Empty;
    public int Version { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public string? CreatedBy { get; set; }
}

/// <summary>Migration coordinates every SQLite Definitions call site must agree on.</summary>
public static class SqliteDefinitionsSchema
{
    public const string HistoryTable = "__ef_history_definitions";
    public const string MigrationsAssembly = "Shokunin.Modules.Definitions.Persistence.Sqlite";
}
