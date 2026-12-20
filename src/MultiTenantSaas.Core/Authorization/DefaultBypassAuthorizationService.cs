using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Core.Options;

namespace MultiTenantSaas.Core.Authorization;

/// <summary>
/// Enforces break-glass cross-tenant bypass authorization: requires platform admin, non-empty reason,
/// bounded lifetime, and durable audit emission prior to returning a <see cref="BypassGrant"/> (ADR-004).
/// </summary>
public sealed class DefaultBypassAuthorizationService : IBypassAuthorizationService
{
    private readonly MultiTenantSaasCoreOptions _options;
    private readonly ITenantAuditDispatcher _auditDispatcher;
    private readonly TimeProvider _timeProvider;

    public DefaultBypassAuthorizationService(
        IOptions<MultiTenantSaasCoreOptions> options,
        ITenantAuditDispatcher auditDispatcher,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(auditDispatcher);
        _options = options.Value;
        _auditDispatcher = auditDispatcher;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async ValueTask<BypassGrant> AuthorizeBypassAsync(
        TenantPrincipalContext principal,
        string reason,
        IReadOnlySet<TenantId>? targetTenants,
        TimeSpan requestedDuration,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (!principal.IsAuthenticated || !principal.IsPlatformAdmin || string.IsNullOrWhiteSpace(principal.SubjectId))
        {
            throw new TenantBypassDeniedException(
                "bypass.unauthorized",
                "Cross-tenant bypass requires an authenticated platform administrator identity.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new TenantBypassDeniedException(
                "bypass.reason_required",
                "Cross-tenant bypass requires an explicit non-empty justification reason.");
        }

        if (requestedDuration <= TimeSpan.Zero || requestedDuration > _options.MaxBypassDuration)
        {
            throw new TenantBypassDeniedException(
                "bypass.invalid_duration",
                $"Requested bypass duration must be positive and at most {_options.MaxBypassDuration}.");
        }

        var now = _timeProvider.GetUtcNow();
        var grant = new BypassGrant(
            GrantId: Guid.CreateVersion7(),
            ActorId: principal.SubjectId,
            Reason: reason.Trim(),
            IssuedAtUtc: now,
            ExpiresAtUtc: now.Add(requestedDuration),
            TargetTenants: targetTenants is null ? null : new HashSet<TenantId>(targetTenants),
            CorrelationId: correlationId);

        // Always fail closed if the bypass grant itself cannot be durably audited.
        var auditEvent = new TenantAuditEvent(
            EventId: Guid.CreateVersion7(),
            EventType: "tenant.bypass.granted",
            OccurredAtUtc: now,
            TenantId: null,
            ActorId: grant.ActorId,
            CorrelationId: grant.CorrelationId ?? grant.GrantId.ToString("N"),
            Outcome: "Allowed",
            Reason: grant.Reason,
            Metadata: new Dictionary<string, string>
            {
                ["grantId"] = grant.GrantId.ToString("D"),
                ["expiresAtUtc"] = grant.ExpiresAtUtc.ToString("O"),
                ["targetCount"] = (grant.TargetTenants?.Count ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)
            });

        await _auditDispatcher.DispatchAsync(auditEvent, AuditFailurePolicy.FailClosed, cancellationToken)
            .ConfigureAwait(false);

        return grant;
    }
}
