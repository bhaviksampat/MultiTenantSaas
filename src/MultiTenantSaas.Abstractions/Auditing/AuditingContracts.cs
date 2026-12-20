using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Abstractions.Auditing;

/// <summary>
/// Defines behavior when persisting a security audit event fails (ADR-004).
/// </summary>
public enum AuditFailurePolicy
{
    /// <summary>Abort the security-sensitive operation if durable audit persistence fails.</summary>
    FailClosed = 0,

    /// <summary>Buffer in memory with critical error logging when availability is explicitly prioritized.</summary>
    BufferAndAlert = 1
}

/// <summary>
/// Structured security audit record supporting optional SHA-256 hash chaining for tamper evidence.
/// </summary>
public sealed record TenantAuditEvent(
    Guid EventId,
    string EventType,
    DateTimeOffset OccurredAtUtc,
    TenantId? TenantId,
    string? ActorId,
    string CorrelationId,
    string Outcome,
    string Reason,
    IReadOnlyDictionary<string, string>? Metadata = null,
    string? PreviousEventHash = null,
    string? EventHash = null);

/// <summary>
/// Sink responsible for durably persisting tenant security audit events.
/// </summary>
public interface ITenantAuditSink
{
    ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default);
}

/// <summary>
/// Dispatches security audit events enforcing <see cref="AuditFailurePolicy"/> and tamper-evidence chaining.
/// </summary>
public interface ITenantAuditDispatcher
{
    ValueTask DispatchAsync(
        TenantAuditEvent auditEvent,
        AuditFailurePolicy? overridePolicy = null,
        CancellationToken cancellationToken = default);
}
