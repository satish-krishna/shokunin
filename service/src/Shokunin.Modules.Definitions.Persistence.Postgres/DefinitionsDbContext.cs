using System;
using Microsoft.EntityFrameworkCore;

namespace Shokunin.Modules.Definitions.Persistence.Postgres;

/// <summary>
/// The catalog's own EF context, against the SAME physical database every other context uses
/// (ADR-0021's one store for all data). Its own migrations and its own history table: two contexts
/// sharing one history table would each read the other's rows as their own and skip real migrations
/// (ADR-0029).
/// </summary>
public class DefinitionsDbContext(DbContextOptions<DefinitionsDbContext> options) : DbContext(options)
{
    public DbSet<DefinitionRow> Definitions => Set<DefinitionRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DefinitionRow>(b =>
        {
            b.ToTable("definitions");

            // The composite key IS the concurrency arbiter, not a modeling nicety. Postgres backs a
            // composite primary key with a unique index, so two concurrent publishes that both
            // compute the same next version cannot both land: one write wins and the other raises
            // SQLSTATE 23505, which PgDefinitionStore catches and recomputes from. A surrogate key
            // plus a separate unique index would arbitrate identically and would need a surrogate the
            // domain does not mint, which SK0007 exists to forbid.
            b.HasKey(r => new { r.Id, r.Version });

            // See StatechartDbContext's EntityRow.Id for why this is byte order and why it is a
            // column collation rather than an ORDER BY collation. Same reasoning, same hazard: Id is
            // the keyset tiebreak for this table's paging too.
            b.Property(r => r.Id).HasMaxLength(200).UseCollation("C").IsRequired();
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

/// <summary>
/// EF row shape for a catalog entry. A distinct mapped type rather than the domain record itself, so
/// this context owns its persistence shape independently of the port's DTO and a domain rename fails
/// loudly here instead of silently orphaning stored rows (ADR-0029). Kind and Status are stored as
/// their enum NAMES, never their ordinals: an ordinal makes reordering an enum a silent data
/// corruption, and the roadmap's numeric-enum item is about routing, not about storage.
/// </summary>
public class DefinitionRow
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

/// <summary>Migration coordinates every call site must agree on. See TriageSchema for why these are
/// constants rather than literals repeated at each call site.</summary>
public static class DefinitionsSchema
{
    public const string HistoryTable = "__ef_history_definitions";
    public const string MigrationsAssembly = "Shokunin.Modules.Definitions.Persistence.Postgres";
    public const string ProbeTable = "definitions";
}
