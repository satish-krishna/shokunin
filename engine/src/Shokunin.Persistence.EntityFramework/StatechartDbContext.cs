using System;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// The shared EF store resource for the statechart runtime's <see cref="IEntityStore"/> (ADR-0018,
/// ADR-0021): an <c>entities</c> table holding the lean entity projection and an append-only
/// <c>transition_log</c> table holding the audit trail. This is the "one physical store resource"
/// module persistence assemblies (Task 5) bind to rather than opening their own connection.
/// </summary>
/// <remarks>
/// Test isolation (one fresh, empty set of tables per <c>NewStore()</c> call in the contract test
/// suite) is handled by <c>Shokunin.Persistence.Postgres.Tests</c>' <c>TestDb</c> helper pointing
/// each context at its own, uniquely-named Postgres DATABASE rather than by varying anything on
/// this type: <see cref="Database.EnsureCreated"/> only creates schema objects the first time a
/// given physical database is seen -- once a database exists, later calls against it are a no-op
/// even against an otherwise-empty schema -- so isolating by schema name alone (with one shared
/// database) would silently skip table creation for every store after the first.
/// </remarks>
public class StatechartDbContext(DbContextOptions<StatechartDbContext> options) : DbContext(options)
{
    public DbSet<EntityRow> Entities => Set<EntityRow>();
    public DbSet<TransitionLogRow> TransitionLog => Set<TransitionLogRow>();

    /// <summary>The Postgres-side half of the day-one module-store split (ADR-0021, Task 5): triage
    /// rows live in this SAME <c>DbContext</c>/database as the entity store -- one store for all
    /// data -- rather than a module persistence assembly opening its own connection. Bound by
    /// <c>Shokunin.Modules.Workflows.Persistence.Postgres.PgTriageDecisionStore</c>.</summary>
    public DbSet<TriageDecisionRow> TriageDecisions => Set<TriageDecisionRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<EntityRow>(b =>
        {
            b.ToTable("entities");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasMaxLength(200).IsRequired();
            b.Property(e => e.EntityType).IsRequired();
            b.Property(e => e.State).IsRequired();
            b.Property(e => e.Data)
                .HasConversion(new JObjectValueConverter())
                .HasColumnType("text");
        });

        modelBuilder.Entity<TransitionLogRow>(b =>
        {
            b.ToTable("transition_log");
            b.HasKey(r => r.RowId);
            b.Property(r => r.RowId).ValueGeneratedOnAdd();
            b.Property(r => r.EntityId).IsRequired();
            b.Property(r => r.From).IsRequired();
            b.Property(r => r.Event).IsRequired();
            b.Property(r => r.To).IsRequired();
            b.HasIndex(r => new { r.EntityId, r.RowId });
        });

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
/// EF row shape for <see cref="EntityInstance"/>. Kept as a distinct mapped type (rather than
/// mapping <see cref="EntityInstance"/> itself) so the DbContext owns its own persistence shape
/// independently of the runtime port's DTO; <see cref="EfEntityStore"/> translates between the two.
/// </summary>
public class EntityRow
{
    public string Id { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public EntityStatus Status { get; set; }
    public JObject Data { get; set; } = new();
    public long Seq { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

/// <summary>
/// EF row shape for one <see cref="TransitionRecord"/>. <see cref="RowId"/> is a store-owned,
/// auto-generated append-order key -- <see cref="TransitionRecord"/> itself has no such field, and
/// none is needed by the <see cref="IEntityStore"/> port.
/// </summary>
public class TransitionLogRow
{
    public long RowId { get; set; }
    public string EntityId { get; set; } = string.Empty;
    public long Seq { get; set; }
    public string From { get; set; } = string.Empty;
    public string Event { get; set; } = string.Empty;
    public string? Guard { get; set; }
    public string To { get; set; } = string.Empty;
    public string? By { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// EF row shape for a triage decision (<c>Shokunin.Modules.Workflows.Domain.TriageDecision</c>) --
/// kept as a distinct mapped type here, like <see cref="EntityRow"/>/<see cref="TransitionLogRow"/>,
/// so this engine-level <see cref="StatechartDbContext"/> owns its own persistence shape
/// independently of the module's port DTO (which this project, by design, never references --
/// ADR-0021's module-store split means the engine adapter has no dependency on any module).
/// <c>Shokunin.Modules.Workflows.Persistence.Postgres.PgTriageDecisionStore</c> translates between
/// the two.
/// </summary>
public class TriageDecisionRow
{
    public string Id { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public string RecommendedAction { get; set; } = string.Empty;
    public string Decision { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
