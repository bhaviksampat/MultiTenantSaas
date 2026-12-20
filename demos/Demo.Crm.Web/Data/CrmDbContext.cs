using Demo.Crm.Web.Domain;
using Microsoft.EntityFrameworkCore;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.EntityFrameworkCore;

namespace Demo.Crm.Web.Data;

/// <summary>
/// Ordinary CRM DbContext inheriting <see cref="MultiTenantDbContextBase"/> from the NuGet package.
/// Automatic TenantFilter + SoftDeleteFilter separation and immutable per-DbContext tenant binding.
/// </summary>
public sealed class CrmDbContext(
    DbContextOptions<CrmDbContext> options,
    ITenantContextAccessor tenantContextAccessor) : MultiTenantDbContextBase(options, tenantContextAccessor)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Deal> Deals => Set<Deal>();
}

/// <summary>
/// Separate local CRM platform tables (tenant metadata cache mirror, authoritative user memberships,
/// and durable webhook replay nonces). Kept distinct from tenant-scoped domain entities.
/// </summary>
public sealed class CrmDirectoryDbContext(DbContextOptions<CrmDirectoryDbContext> options) : DbContext(options)
{
    public DbSet<LocalTenantRecord> Tenants => Set<LocalTenantRecord>();
    public DbSet<UserTenantMembership> Memberships => Set<UserTenantMembership>();
    public DbSet<UsedWebhookNonce> UsedNonces => Set<UsedWebhookNonce>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<LocalTenantRecord>(e =>
        {
            e.HasKey(t => t.TenantId);
            e.HasIndex(t => t.Slug).IsUnique();
        });
        modelBuilder.Entity<UserTenantMembership>(e =>
        {
            e.HasKey(m => new { m.SubjectId, m.TenantId });
        });
        modelBuilder.Entity<UsedWebhookNonce>(e =>
        {
            e.HasKey(n => n.Nonce);
        });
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

public sealed class UsedWebhookNonce
{
    public required string Nonce { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
}
