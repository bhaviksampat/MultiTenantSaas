using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Core.Context;

/// <summary>
/// Immutable internal implementation of <see cref="ITenantContext"/>.
/// Constructed only inside MultiTenantSaas.Core after validation/authorization.
/// </summary>
public sealed record TenantContext(
    TenantId TenantId,
    TenantSlug TenantSlug,
    TenantStatus Status,
    IsolationMode IsolationMode,
    string Tier,
    long MetadataVersion,
    string CorrelationId,
    bool IsAuthenticated,
    bool IsBypassActive,
    BypassGrant? BypassGrant,
    DateTimeOffset EstablishedAtUtc) : ITenantContext
{
    public static TenantContext FromMetadata(
        TenantMetadata metadata,
        string correlationId,
        bool isAuthenticated,
        DateTimeOffset establishedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);

        return new TenantContext(
            metadata.TenantId,
            metadata.TenantSlug,
            metadata.Status,
            metadata.IsolationMode,
            metadata.Tier,
            metadata.MetadataVersion,
            correlationId,
            isAuthenticated,
            IsBypassActive: false,
            BypassGrant: null,
            establishedAtUtc);
    }

    public static TenantContext ForBypass(BypassGrant grant, DateTimeOffset establishedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(grant);

        return new TenantContext(
            TenantId.Empty,
            default,
            TenantStatus.Active,
            IsolationMode.SharedDatabase,
            Tier: "platform-bypass",
            MetadataVersion: 0,
            grant.CorrelationId ?? grant.GrantId.ToString("N"),
            IsAuthenticated: true,
            IsBypassActive: true,
            BypassGrant: grant,
            establishedAtUtc);
    }
}
