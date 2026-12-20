using Demo.Inventory.Web.Domain;
using Microsoft.EntityFrameworkCore;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.EntityFrameworkCore;

namespace Demo.Inventory.Web.Data;

public sealed class InventoryDbContext(
    DbContextOptions<InventoryDbContext> options,
    ITenantContextAccessor tenantContextAccessor) : MultiTenantDbContextBase(options, tenantContextAccessor)
{
    public DbSet<Warehouse> Warehouses => Set<Warehouse>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<StockMovement> StockMovements => Set<StockMovement>();
    public DbSet<RestockOrder> RestockOrders => Set<RestockOrder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<RestockOrder>()
            .HasIndex(r => new { r.TenantId, r.IdempotencyKey })
            .IsUnique();
    }
}

public sealed class InventoryPlatformDbContext(DbContextOptions<InventoryPlatformDbContext> options) : DbContext(options)
{
    public DbSet<LocalTenantRecord> Tenants => Set<LocalTenantRecord>();
    public DbSet<UserTenantMembership> Memberships => Set<UserTenantMembership>();
    public DbSet<DurableJobRecord> Jobs => Set<DurableJobRecord>();
    public DbSet<InventoryAuditRecord> AuditEntries => Set<InventoryAuditRecord>();
    public DbSet<UsedWebhookNonce> UsedNonces => Set<UsedWebhookNonce>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<LocalTenantRecord>(e =>
        {
            e.HasKey(t => t.TenantId);
            e.HasIndex(t => t.Slug).IsUnique();
        });
        modelBuilder.Entity<UserTenantMembership>(e => e.HasKey(m => new { m.SubjectId, m.TenantId }));
        modelBuilder.Entity<DurableJobRecord>(e =>
        {
            e.HasKey(j => j.Id);
            e.HasIndex(j => new { j.TenantId, j.IdempotencyKey }).IsUnique();
            e.HasIndex(j => j.Status);
        });
        modelBuilder.Entity<InventoryAuditRecord>(e => e.HasKey(a => a.Id));
        modelBuilder.Entity<UsedWebhookNonce>(e => e.HasKey(n => n.Nonce));
    }
}

public sealed class LocalTenantRecord
{
    public Guid TenantId { get; set; }
    public required string Slug { get; set; }
    public required string DisplayName { get; set; }
    public required string Status { get; set; }
    public required string IsolationMode { get; set; }
    public required string Tier { get; set; }
    public long MetadataVersion { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class UserTenantMembership
{
    public required string SubjectId { get; set; }
    public Guid TenantId { get; set; }
    public required string Role { get; set; }
}

public sealed class DurableJobRecord
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string IdempotencyKey { get; set; }
    public long EnqueuedMetadataVersion { get; set; }
    public required string CorrelationId { get; set; }
    public required string ActorId { get; set; }
    public required string EnvelopeJson { get; set; }
    public required string Status { get; set; }
    public int AttemptCount { get; set; }
    public int MaxAttempts { get; set; } = 3;
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
}

public sealed class InventoryAuditRecord
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string EventType { get; set; }
    public required string ActorId { get; set; }
    public required string Outcome { get; set; }
    public required string Detail { get; set; }
    public DateTimeOffset OccurredAtUtc { get; set; }
}

public sealed class UsedWebhookNonce
{
    public required string Nonce { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
}
