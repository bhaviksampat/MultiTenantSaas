using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Resolution;

namespace MultiTenantSaas.Core.Options;

/// <summary>
/// Core runtime configuration options for MultiTenantSaas.
/// </summary>
public sealed class MultiTenantSaasCoreOptions
{
    public TenantTrustPolicy TrustPolicy { get; set; } = TenantTrustPolicy.RejectConflictingAuthoritative;

    public AuditFailurePolicy AuditFailurePolicy { get; set; } = AuditFailurePolicy.FailClosed;

    /// <summary>
    /// Bounded TTL for cached tenant metadata (protects against missed distributed invalidations).
    /// </summary>
    public TimeSpan MetadataCacheTtl { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Maximum allowed lifetime for a single break-glass bypass grant.
    /// </summary>
    public TimeSpan MaxBypassDuration { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Maximum buffered audit events when <see cref="AuditFailurePolicy.BufferAndAlert"/> is active.
    /// </summary>
    public int MaxAuditBufferSize { get; set; } = 1024;
}
