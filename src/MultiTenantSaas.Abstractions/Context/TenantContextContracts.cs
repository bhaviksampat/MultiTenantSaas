using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Abstractions.Context;

/// <summary>
/// Strictly immutable public contract describing the validated tenant execution context.
/// Mutable scope management lives exclusively inside MultiTenantSaas.Core (ADR-002).
/// </summary>
public interface ITenantContext
{
    TenantId TenantId { get; }
    TenantSlug TenantSlug { get; }
    TenantStatus Status { get; }
    IsolationMode IsolationMode { get; }
    string Tier { get; }
    long MetadataVersion { get; }
    string CorrelationId { get; }
    bool IsAuthenticated { get; }
    bool IsBypassActive { get; }
    BypassGrant? BypassGrant { get; }
    DateTimeOffset EstablishedAtUtc { get; }
}

/// <summary>
/// Immutable, time-bounded authorization grant required for cross-tenant administrative bypass operations.
/// </summary>
public sealed record BypassGrant(
    Guid GrantId,
    string ActorId,
    string Reason,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlySet<TenantId>? TargetTenants = null,
    string? CorrelationId = null)
{
    public bool IsExpired(DateTimeOffset utcNow) => utcNow >= ExpiresAtUtc;

    public bool Permits(TenantId tenantId) =>
        TargetTenants is null || TargetTenants.Count == 0 || TargetTenants.Contains(tenantId);
}

/// <summary>
/// Read-only accessor for the current ambient tenant context.
/// </summary>
public interface ITenantContextAccessor
{
    /// <summary>
    /// Gets the current validated tenant context, or <c>null</c> if none is established.
    /// </summary>
    ITenantContext? Current { get; }

    /// <summary>
    /// Gets the current validated tenant context, failing closed with <c>TenantContextMissingException</c> if absent.
    /// </summary>
    ITenantContext Required { get; }
}

/// <summary>
/// Creates LIFO-disposed execution scopes for validated tenant contexts and authorized bypass grants.
/// </summary>
public interface ITenantScopeFactory
{
    IDisposable BeginScope(ITenantContext context);

    IDisposable BeginBypassScope(BypassGrant grant);

    /// <summary>
    /// Explicitly suppresses ambient tenant context flow for unrelated fire-and-forget work.
    /// </summary>
    IDisposable BeginSuppressedScope();
}
