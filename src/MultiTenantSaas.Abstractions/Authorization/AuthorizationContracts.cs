using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Abstractions.Resolution;

namespace MultiTenantSaas.Abstractions.Authorization;

/// <summary>
/// Host-agnostic representation of an authenticated (or anonymous) principal for tenant authorization.
/// </summary>
public sealed record TenantPrincipalContext(
    bool IsAuthenticated,
    string? SubjectId,
    bool IsPlatformAdmin,
    IReadOnlySet<TenantId> AuthorizedTenants,
    IReadOnlyCollection<string> Roles,
    bool EndpointAllowsHintResolution = false)
{
    public static readonly TenantPrincipalContext Anonymous =
        new(false, null, false, new HashSet<TenantId>(), Array.Empty<string>(), false);
}

/// <summary>
/// Decision returned by <see cref="ITenantAuthorizationService"/>.
/// </summary>
public sealed record TenantAuthorizationResult(
    bool IsAllowed,
    string? FailureCode = null,
    string? FailureReason = null,
    bool IsSecurityViolation = false,
    bool IsIdentityConflict = false)
{
    public static readonly TenantAuthorizationResult Allowed = new(true);

    public static TenantAuthorizationResult Deny(
        string code,
        string reason,
        bool isSecurityViolation = false,
        bool isIdentityConflict = false) =>
        new(false, code, reason, isSecurityViolation, isIdentityConflict);
}

/// <summary>
/// Separates authorization from resolution: determines whether a principal is permitted to access a resolved tenant.
/// </summary>
public interface ITenantAuthorizationService
{
    ValueTask<TenantAuthorizationResult> AuthorizeAsync(
        TenantPrincipalContext principal,
        TenantMetadata resolvedTenant,
        IReadOnlyList<TenantCandidate> candidates,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Authorizes explicit, time-bounded cross-tenant break-glass bypass operations (ADR-004).
/// </summary>
public interface IBypassAuthorizationService
{
    ValueTask<BypassGrant> AuthorizeBypassAsync(
        TenantPrincipalContext principal,
        string reason,
        IReadOnlySet<TenantId>? targetTenants,
        TimeSpan requestedDuration,
        string? correlationId = null,
        CancellationToken cancellationToken = default);
}
