using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Abstractions.Metadata;

/// <summary>
/// Provider-agnostic storage placement descriptor resolved per tenant (ADR-003).
/// </summary>
public sealed record TenantStorageDescriptor(
    IsolationMode IsolationMode,
    string? SchemaName = null,
    string? ConnectionKey = null,
    string? SecretReference = null,
    string? Region = null,
    int? MaxPoolSize = null);

/// <summary>
/// Immutable snapshot of tenant metadata used for authorization, routing, caching, and lifecycle checks.
/// </summary>
public sealed record TenantMetadata(
    TenantId TenantId,
    TenantSlug TenantSlug,
    string DisplayName,
    TenantStatus Status,
    IsolationMode IsolationMode,
    string Tier,
    long MetadataVersion,
    TenantStorageDescriptor Storage,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Tenant registry read store.
/// </summary>
public interface ITenantStore
{
    ValueTask<TenantMetadata?> FindByIdAsync(TenantId tenantId, CancellationToken cancellationToken = default);
    ValueTask<TenantMetadata?> FindBySlugAsync(TenantSlug slug, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<TenantId>> ListActiveIdsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Decouples tenant storage resolution from ORM / EF Core configuration.
/// </summary>
public interface ITenantStorageProvider
{
    ValueTask<TenantStorageDescriptor> GetStorageDescriptorAsync(
        TenantId tenantId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Versioned metadata cache contract supporting explicit invalidation across nodes.
/// </summary>
public interface ITenantMetadataCache
{
    bool TryGetById(TenantId tenantId, out TenantMetadata? metadata);
    bool TryGetBySlug(TenantSlug slug, out TenantMetadata? metadata);
    void Store(TenantMetadata metadata);
    void Invalidate(TenantId tenantId, TenantSlug? slug = null);
}
