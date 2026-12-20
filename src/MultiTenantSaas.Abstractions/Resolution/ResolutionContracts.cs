using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Abstractions.Resolution;

/// <summary>
/// Trust classification for a tenant identifier source (ADR-001).
/// </summary>
public enum TrustLevel
{
    /// <summary>Cryptographically verified or server-bound source (e.g., JWT claim, API key).</summary>
    Authoritative = 0,

    /// <summary>Caller-controlled routing hint (e.g., subdomain, route segment, HTTP header).</summary>
    Hint = 1
}

/// <summary>
/// Explicit policy governing how conflicting or hint-only tenant identities are handled.
/// </summary>
public enum TenantTrustPolicy
{
    /// <summary>
    /// Rejects conflicting authoritative identities and rejects hint mismatches against authoritative identity.
    /// Allows hint-only only on explicitly designated unauthenticated/public endpoints.
    /// </summary>
    RejectConflictingAuthoritative = 0,

    /// <summary>
    /// Additionally allows explicit platform-admin tenant switching when an authoritative identity mismatches a hint,
    /// provided <c>ITenantAuthorizationService</c> verifies platform-admin privilege and emits an audit event.
    /// </summary>
    AllowPlatformAdminHintSwitch = 1
}

/// <summary>
/// A single tenant identifier candidate extracted from an inbound request or envelope.
/// </summary>
public sealed record TenantCandidate(
    string Source,
    TrustLevel TrustLevel,
    TenantId? TenantId,
    TenantSlug? Slug,
    bool IsMalformed = false,
    string? RawIdentifier = null)
{
    public bool HasIdentifier => TenantId is { IsEmpty: false } || Slug is { IsEmpty: false };

    public static TenantCandidate FromId(string source, TrustLevel trustLevel, TenantId id) =>
        new(source, trustLevel, id, null, false, id.ToString());

    public static TenantCandidate FromSlug(string source, TrustLevel trustLevel, TenantSlug slug) =>
        new(source, trustLevel, null, slug, false, slug.Value);

    public static TenantCandidate Malformed(string source, TrustLevel trustLevel, string? raw) =>
        new(source, trustLevel, null, null, true, raw);
}

public enum TenantResolutionStatus
{
    Resolved = 0,
    Missing = 1,
    Invalid = 2,
    Conflict = 3,
    Unknown = 4
}

/// <summary>
/// Result of tenant resolution. Resolving NEVER grants authorization.
/// </summary>
public sealed record TenantResolutionResult(
    TenantResolutionStatus Status,
    TenantId? TenantId,
    TenantSlug? Slug,
    IReadOnlyList<TenantCandidate> Candidates,
    string? FailureCode = null,
    string? FailureReason = null)
{
    public bool IsResolved => Status == TenantResolutionStatus.Resolved && (TenantId is { IsEmpty: false } || Slug is { IsEmpty: false });

    public static TenantResolutionResult Resolved(TenantId? id, TenantSlug? slug, IReadOnlyList<TenantCandidate> candidates) =>
        new(TenantResolutionStatus.Resolved, id, slug, candidates);

    public static TenantResolutionResult Missing(IReadOnlyList<TenantCandidate> candidates) =>
        new(TenantResolutionStatus.Missing, null, null, candidates, "tenant.missing", "No tenant identifier was provided.");

    public static TenantResolutionResult Invalid(IReadOnlyList<TenantCandidate> candidates, string code, string reason) =>
        new(TenantResolutionStatus.Invalid, null, null, candidates, code, reason);

    public static TenantResolutionResult Conflict(IReadOnlyList<TenantCandidate> candidates, string code, string reason) =>
        new(TenantResolutionStatus.Conflict, null, null, candidates, code, reason);

    public static TenantResolutionResult Unknown(IReadOnlyList<TenantCandidate> candidates, string reason) =>
        new(TenantResolutionStatus.Unknown, null, null, candidates, "tenant.unknown", reason);
}

/// <summary>
/// Extracts tenant identifier candidates from an arbitrary request/input bag.
/// </summary>
public interface ITenantCandidateSource
{
    string SourceName { get; }
    TrustLevel TrustLevel { get; }
    ValueTask<TenantCandidate?> ExtractAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves candidate tenant identities WITHOUT authorizing access.
/// </summary>
public interface ITenantResolver
{
    ValueTask<TenantResolutionResult> ResolveAsync(CancellationToken cancellationToken = default);
}
