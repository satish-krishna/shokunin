using System;
using Microsoft.EntityFrameworkCore;

namespace Shokunin.Modules.Workflows.Persistence.Postgres;

/// <summary>
/// This module's own EF context, against the SAME physical database the engine's StatechartDbContext
/// uses (ADR-0021's one store for all data). Two contexts, one database: the module owns its table
/// and its migrations, and the engine no longer declares a module's schema (ADR-0029).
/// </summary>
public class TriageDbContext(DbContextOptions<TriageDbContext> options) : DbContext(options)
{
    public DbSet<TriageDecisionRow> TriageDecisions => Set<TriageDecisionRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TriageDecisionRow>(b =>
        {
            b.ToTable("triage_decisions");
            b.HasKey(r => r.Id);
            b.Property(r => r.Id).HasMaxLength(200).IsRequired();
            b.Property(r => r.Severity).IsRequired();
            b.Property(r => r.RecommendedAction).IsRequired();
            b.Property(r => r.Decision).IsRequired();
            // All() sorts by this column -- the store owns order (per the swapping-providers
            // findings), not incidental DB return order; see PgTriageDecisionStore.All /
            // MongoTriageDecisionStore.All and TriageDecisionStoreContractTests' ordering fact.
            b.HasIndex(r => r.CreatedUtc);
        });
    }
}

/// <summary>
/// EF row shape for a triage decision (<c>Shokunin.Modules.Workflows.Domain.TriageDecision</c>) --
/// kept as a distinct mapped type, like the engine's own row types, so this module-level
/// <see cref="TriageDbContext"/> owns its own persistence shape independently of the module's port
/// DTO. <see cref="PgTriageDecisionStore"/> translates between the two.
/// </summary>
public class TriageDecisionRow
{
    public string Id { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public string RecommendedAction { get; set; } = string.Empty;
    public string Decision { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}

/// <summary>Migration coordinates every call site must agree on. See StatechartSchema for why.</summary>
public static class TriageSchema
{
    public const string HistoryTable = "__ef_history_workflows";
    public const string MigrationsAssembly = "Shokunin.Modules.Workflows.Persistence.Postgres";
    public const string ProbeTable = "triage_decisions";
}
