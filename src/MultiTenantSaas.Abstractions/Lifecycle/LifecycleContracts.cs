using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Abstractions.Lifecycle;

/// <summary>
/// Extensibility hooks invoked during tenant lifecycle transitions (provisioning, suspension, offboarding).
/// </summary>
public interface ITenantLifecycleHook
{
    ValueTask OnStatusChangingAsync(
        TenantMetadata current,
        TenantStatus targetStatus,
        CancellationToken cancellationToken = default);

    ValueTask OnStatusChangedAsync(
        TenantMetadata previous,
        TenantMetadata updated,
        CancellationToken cancellationToken = default);
}
