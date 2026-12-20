using MultiTenantSaas.Abstractions.Resolution;

namespace MultiTenantSaas.Core.Resolution;

/// <summary>
/// Pure, deterministic evaluator implementing the ADR-001 candidate resolution and conflict rules.
/// Resolving NEVER authorizes access.
/// </summary>
public static class TenantResolutionEvaluator
{
    public static TenantResolutionResult Evaluate(IReadOnlyList<TenantCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        if (candidates.Count == 0)
        {
            return TenantResolutionResult.Missing(candidates);
        }

        // Any malformed candidate fails closed immediately — never fall back to another candidate.
        var malformed = candidates.FirstOrDefault(c => c.IsMalformed);
        if (malformed is not null)
        {
            return TenantResolutionResult.Invalid(
                candidates,
                "tenant.malformed",
                $"Tenant identifier from source '{malformed.Source}' is malformed.");
        }

        var withValues = candidates.Where(c => c.HasIdentifier).ToList();
        if (withValues.Count == 0)
        {
            return TenantResolutionResult.Missing(candidates);
        }

        var authoritative = withValues.Where(c => c.TrustLevel == TrustLevel.Authoritative).ToList();
        var hints = withValues.Where(c => c.TrustLevel == TrustLevel.Hint).ToList();

        // Check conflicting authoritative identities immediately (always forbidden).
        if (authoritative.Count > 1 && HasConflict(authoritative))
        {
            return TenantResolutionResult.Conflict(
                candidates,
                "tenant.authoritative_conflict",
                "Multiple authoritative sources provided conflicting tenant identifiers.");
        }

        // If authoritative exists, pick it as the primary candidate (hints are still retained for AuthZ conflict checks).
        if (authoritative.Count > 0)
        {
            var primary = authoritative[0];
            return TenantResolutionResult.Resolved(primary.TenantId, primary.Slug, candidates);
        }

        // Hint-only: check conflicting hints.
        if (hints.Count > 1 && HasConflict(hints))
        {
            return TenantResolutionResult.Conflict(
                candidates,
                "tenant.hint_conflict",
                "Multiple hint sources provided conflicting tenant identifiers.");
        }

        var primaryHint = hints[0];
        return TenantResolutionResult.Resolved(primaryHint.TenantId, primaryHint.Slug, candidates);
    }

    internal static bool AreEquivalent(TenantCandidate left, TenantCandidate right)
    {
        if (left.TenantId is { IsEmpty: false } leftId && right.TenantId is { IsEmpty: false } rightId)
        {
            return leftId == rightId;
        }

        if (left.Slug is { IsEmpty: false } leftSlug && right.Slug is { IsEmpty: false } rightSlug)
        {
            return leftSlug == rightSlug;
        }

        // Different representations (Id vs Slug) cannot be proved equal purely syntactically;
        // caller must compare against resolved TenantMetadata in ITenantAuthorizationService.
        return false;
    }

    private static bool HasConflict(List<TenantCandidate> group)
    {
        var anchor = group[0];
        for (var i = 1; i < group.Count; i++)
        {
            if (!AreEquivalent(anchor, group[i]))
            {
                return true;
            }
        }

        return false;
    }
}
