using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Resolution;
using MultiTenantSaas.Core.Options;

namespace MultiTenantSaas.Core.Authorization;

/// <summary>
/// Default policy implementation strictly separating tenant authorization from resolution (ADR-001).
/// Enforces the exact trust hierarchy, conflict matrix, and multi-tenant principal membership checks.
/// </summary>
public sealed class DefaultTenantAuthorizationService : ITenantAuthorizationService
{
    private readonly MultiTenantSaasCoreOptions _options;

    public DefaultTenantAuthorizationService(IOptions<MultiTenantSaasCoreOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
    }

    public ValueTask<TenantAuthorizationResult> AuthorizeAsync(
        TenantPrincipalContext principal,
        TenantMetadata resolvedTenant,
        IReadOnlyList<TenantCandidate> candidates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(resolvedTenant);
        ArgumentNullException.ThrowIfNull(candidates);

        // Malformed candidate anywhere fails closed immediately.
        if (candidates.Any(c => c.IsMalformed))
        {
            return ValueTask.FromResult(TenantAuthorizationResult.Deny(
                "tenant.malformed_candidate",
                "One or more tenant candidates were malformed.",
                isSecurityViolation: true));
        }

        var activeCandidates = candidates.Where(c => c.HasIdentifier).ToList();
        var authoritative = activeCandidates.Where(c => c.TrustLevel == TrustLevel.Authoritative).ToList();
        var hints = activeCandidates.Where(c => c.TrustLevel == TrustLevel.Hint).ToList();

        // 1. Authoritative sources must ALL match the resolved tenant.
        foreach (var auth in authoritative)
        {
            if (!MatchesTenant(auth, resolvedTenant))
            {
                return ValueTask.FromResult(TenantAuthorizationResult.Deny(
                    "tenant.authoritative_conflict",
                    $"Authoritative source '{auth.Source}' does not match resolved tenant '{resolvedTenant.TenantId}'.",
                    isSecurityViolation: true,
                    isIdentityConflict: true));
            }
        }

        // 2. Hint-only handling (no authoritative source).
        if (authoritative.Count == 0)
        {
            if (principal.IsAuthenticated)
            {
                return ValueTask.FromResult(TenantAuthorizationResult.Deny(
                    "tenant.authoritative_required",
                    "Authenticated requests require an authoritative tenant identity source.",
                    isSecurityViolation: true));
            }

            if (!principal.EndpointAllowsHintResolution)
            {
                return ValueTask.FromResult(TenantAuthorizationResult.Deny(
                    "tenant.hint_disallowed",
                    "Hint-only tenant resolution is not permitted on this endpoint."));
            }

            foreach (var hint in hints)
            {
                if (!MatchesTenant(hint, resolvedTenant))
                {
                    return ValueTask.FromResult(TenantAuthorizationResult.Deny(
                        "tenant.hint_conflict",
                        $"Hint source '{hint.Source}' conflicts with resolved tenant '{resolvedTenant.TenantId}'.",
                        isIdentityConflict: true));
                }
            }

            return ValueTask.FromResult(TenantAuthorizationResult.Allowed);
        }

        // 3. Authoritative + Hint mismatch check.
        var hasHintMismatch = hints.Any(h => !MatchesTenant(h, resolvedTenant));
        if (hasHintMismatch)
        {
            var canPlatformSwitch =
                _options.TrustPolicy == TenantTrustPolicy.AllowPlatformAdminHintSwitch &&
                principal.IsPlatformAdmin;

            if (!canPlatformSwitch)
            {
                return ValueTask.FromResult(TenantAuthorizationResult.Deny(
                    "tenant.identity_conflict",
                    "Hint tenant identifier conflicts with the authoritative tenant identity.",
                    isSecurityViolation: true,
                    isIdentityConflict: true));
            }
        }

        // 4. Authenticated principal membership check.
        if (!principal.IsAuthenticated)
        {
            return ValueTask.FromResult(TenantAuthorizationResult.Deny(
                "tenant.unauthenticated",
                "An authenticated principal is required when authorizing an authoritative tenant identity."));
        }

        if (principal.IsPlatformAdmin)
        {
            return ValueTask.FromResult(TenantAuthorizationResult.Allowed);
        }

        if (!principal.AuthorizedTenants.Contains(resolvedTenant.TenantId))
        {
            return ValueTask.FromResult(TenantAuthorizationResult.Deny(
                "tenant.membership_denied",
                $"Principal '{principal.SubjectId}' is not authorized to access tenant '{resolvedTenant.TenantId}'.",
                isSecurityViolation: true));
        }

        return ValueTask.FromResult(TenantAuthorizationResult.Allowed);
    }

    private static bool MatchesTenant(TenantCandidate candidate, TenantMetadata tenant)
    {
        if (candidate.TenantId is { IsEmpty: false } id && id != tenant.TenantId)
        {
            return false;
        }

        if (candidate.Slug is { IsEmpty: false } slug && slug != tenant.TenantSlug)
        {
            return false;
        }

        return candidate.HasIdentifier;
    }
}
