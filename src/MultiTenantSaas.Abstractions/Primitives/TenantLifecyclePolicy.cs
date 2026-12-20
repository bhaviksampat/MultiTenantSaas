namespace MultiTenantSaas.Abstractions.Primitives;

/// <summary>
/// Defines the exact frozen legal state transitions and allowed operations for the 8-state
/// <see cref="TenantStatus"/> machine (ADR-006).
/// Recovery from <see cref="TenantStatus.Failed"/> and resuming <see cref="TenantStatus.Offboarding"/>
/// are explicit product decisions.
/// </summary>
public static class TenantLifecyclePolicy
{
    private static readonly Dictionary<TenantStatus, IReadOnlySet<TenantStatus>> LegalTransitions = new()
    {
        [TenantStatus.Pending] = new HashSet<TenantStatus>
        {
            TenantStatus.Provisioning,
            TenantStatus.Failed,
            TenantStatus.Archived
        },
        [TenantStatus.Provisioning] = new HashSet<TenantStatus>
        {
            TenantStatus.Active,
            TenantStatus.Failed,
            TenantStatus.Suspended
        },
        [TenantStatus.Active] = new HashSet<TenantStatus>
        {
            TenantStatus.Suspended,
            TenantStatus.ReadOnly,
            TenantStatus.Offboarding
        },
        [TenantStatus.Suspended] = new HashSet<TenantStatus>
        {
            TenantStatus.Active,
            TenantStatus.ReadOnly,
            TenantStatus.Offboarding
        },
        [TenantStatus.ReadOnly] = new HashSet<TenantStatus>
        {
            TenantStatus.Active,
            TenantStatus.Suspended,
            TenantStatus.Offboarding
        },
        [TenantStatus.Offboarding] = new HashSet<TenantStatus>
        {
            TenantStatus.Archived,
            TenantStatus.Failed
        },
        [TenantStatus.Failed] = new HashSet<TenantStatus>
        {
            TenantStatus.Pending,
            TenantStatus.Provisioning,
            TenantStatus.Archived
        },
        [TenantStatus.Archived] = new HashSet<TenantStatus>()
    };

    public static bool CanTransition(TenantStatus from, TenantStatus to) =>
        LegalTransitions.TryGetValue(from, out var allowed) && allowed.Contains(to);

    public static IReadOnlySet<TenantStatus> GetAllowedTransitions(TenantStatus from) =>
        LegalTransitions.TryGetValue(from, out var allowed) ? allowed : new HashSet<TenantStatus>();

    public static bool AllowsReads(TenantStatus status) =>
        status is TenantStatus.Active or TenantStatus.ReadOnly;

    public static bool AllowsWrites(TenantStatus status) =>
        status == TenantStatus.Active;

    public static bool AllowsBackgroundJobs(TenantStatus status) =>
        status == TenantStatus.Active;

    public static bool AllowsProvisioning(TenantStatus status) =>
        status is TenantStatus.Pending or TenantStatus.Provisioning or TenantStatus.Failed;
}
