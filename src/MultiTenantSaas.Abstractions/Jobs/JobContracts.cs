using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Abstractions.Jobs;

/// <summary>
/// Explicit envelope for background jobs and queued messages.
/// Never rely on ambient AsyncLocal flow across asynchronous execution boundaries (ADR-002).
/// </summary>
public interface ITenantWorkItem<out TPayload>
{
    Guid JobId { get; }
    TenantId TenantId { get; }
    long MetadataVersion { get; }
    string CorrelationId { get; }
    string IdempotencyKey { get; }
    string? ActorId { get; }
    DateTimeOffset EnqueuedAtUtc { get; }
    TPayload Payload { get; }
}

/// <summary>
/// Default immutable record implementation of <see cref="ITenantWorkItem{TPayload}"/>.
/// </summary>
public sealed record TenantWorkItem<TPayload>(
    Guid JobId,
    TenantId TenantId,
    long MetadataVersion,
    string CorrelationId,
    string IdempotencyKey,
    string? ActorId,
    DateTimeOffset EnqueuedAtUtc,
    TPayload Payload) : ITenantWorkItem<TPayload>;
