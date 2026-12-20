using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Core.Lifecycle;

/// <summary>
/// Enforces legal 8-state transitions and optimistic concurrency (<see cref="TenantMetadata.MetadataVersion"/>)
/// so concurrent operations such as Provisioning and Suspend cannot produce an invalid lifecycle state (ADR-006).
/// </summary>
public static class TenantLifecycleStateMachine
{
    public static TenantMetadata Transition(
        TenantMetadata current,
        TenantStatus targetStatus,
        long expectedVersion,
        DateTimeOffset utcNow)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (current.MetadataVersion != expectedVersion)
        {
            throw new TenantStateTransitionException(
                current.TenantId,
                current.Status,
                targetStatus,
                $"Concurrency conflict for tenant '{current.TenantId}': expected version {expectedVersion}, actual {current.MetadataVersion}.");
        }

        if (!TenantLifecyclePolicy.CanTransition(current.Status, targetStatus))
        {
            throw new TenantStateTransitionException(current.TenantId, current.Status, targetStatus);
        }

        return current with
        {
            Status = targetStatus,
            MetadataVersion = current.MetadataVersion + 1,
            UpdatedAtUtc = utcNow
        };
    }
}
