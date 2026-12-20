using Microsoft.EntityFrameworkCore;

namespace Demo.ControlPlane.Web.Data;

public sealed class TenantRecord
{
    public Guid TenantId { get; set; }
    public required string Slug { get; set; }
    public required string DisplayName { get; set; }
    public required string Status { get; set; }
    public required string IsolationMode { get; set; }
    public required string Tier { get; set; }
    public long MetadataVersion { get; set; }
    public string? SchemaName { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class AuditEntryRecord
{
    public long SequenceNumber { get; set; }
    public Guid EventId { get; set; }
    public required string EventType { get; set; }
    public DateTimeOffset OccurredAtUtc { get; set; }
    public Guid? TenantId { get; set; }
    public required string ActorId { get; set; }
    public required string CorrelationId { get; set; }
    public required string Outcome { get; set; }
    public required string Reason { get; set; }
    public string? MetadataJson { get; set; }
    public required string PreviousEventHash { get; set; }
    public required string EventHash { get; set; }
}

public sealed class BypassGrantRecord
{
    public Guid GrantId { get; set; }
    public required string ActorId { get; set; }
    public required string Reason { get; set; }
    public required string TargetTenantIdsJson { get; set; }
    public DateTimeOffset IssuedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }
    public string? RevokedBy { get; set; }
    public int UseCount { get; set; }
}

public sealed class OutboxMessageRecord
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public long MetadataVersion { get; set; }
    public required string EventType { get; set; }
    public required string TargetUrl { get; set; }
    public required string PayloadJson { get; set; }
    public required string Nonce { get; set; }
    public required string Status { get; set; } // Pending, Retrying, Delivered, DeadLetter
    public int AttemptCount { get; set; }
    public int MaxAttempts { get; set; } = 3;
    public DateTimeOffset NextAttemptAtUtc { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? DeliveredAtUtc { get; set; }
}

public sealed class IdempotencyRecord
{
    public required string IdempotencyKey { get; set; }
    public Guid TenantId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

public sealed class UsedNonceRecord
{
    public required string Nonce { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
}

public sealed class ControlPlaneDbContext(DbContextOptions<ControlPlaneDbContext> options) : DbContext(options)
{
    public DbSet<TenantRecord> Tenants => Set<TenantRecord>();
    public DbSet<AuditEntryRecord> AuditEntries => Set<AuditEntryRecord>();
    public DbSet<BypassGrantRecord> BypassGrants => Set<BypassGrantRecord>();
    public DbSet<OutboxMessageRecord> OutboxMessages => Set<OutboxMessageRecord>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<UsedNonceRecord> UsedNonces => Set<UsedNonceRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<TenantRecord>(e =>
        {
            e.HasKey(t => t.TenantId);
            e.HasIndex(t => t.Slug).IsUnique();
            e.Property(t => t.MetadataVersion).IsConcurrencyToken();
        });

        modelBuilder.Entity<AuditEntryRecord>(e =>
        {
            e.HasKey(a => a.SequenceNumber);
            e.Property(a => a.SequenceNumber).ValueGeneratedOnAdd();
            e.HasIndex(a => a.EventId).IsUnique();
        });

        modelBuilder.Entity<BypassGrantRecord>(e =>
        {
            e.HasKey(g => g.GrantId);
        });

        modelBuilder.Entity<OutboxMessageRecord>(e =>
        {
            e.HasKey(o => o.Id);
            e.HasIndex(o => o.Nonce).IsUnique();
            e.HasIndex(o => new { o.Status, o.NextAttemptAtUtc });
        });

        modelBuilder.Entity<IdempotencyRecord>(e =>
        {
            e.HasKey(i => i.IdempotencyKey);
        });

        modelBuilder.Entity<UsedNonceRecord>(e =>
        {
            e.HasKey(n => n.Nonce);
        });
    }
}
