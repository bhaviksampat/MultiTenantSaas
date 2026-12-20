using Microsoft.Extensions.Logging;
using MultiTenantSaas.Abstractions.Auditing;

namespace MultiTenantSaas.AspNetCore.Auditing;

/// <summary>
/// Default structured-logging audit sink so plug-and-play apps emit auditable events out of the box.
/// Production deployments should register a durable, append-only sink (SQL, immutable log store, or event bus).
/// </summary>
public sealed class LoggingTenantAuditSink : ITenantAuditSink
{
    private static readonly Action<ILogger, string, string, string?, string, string, string?, Exception?> LogAuditEvent =
        LoggerMessage.Define<string, string, string?, string, string, string?>(
            LogLevel.Information,
            new EventId(2001, nameof(LogAuditEvent)),
            "TenantAudit {EventType} Outcome={Outcome} TenantId={TenantId} Actor={Actor} CorrelationId={CorrelationId} Reason={Reason}");

    private readonly ILogger<LoggingTenantAuditSink> _logger;

    public LoggingTenantAuditSink(ILogger<LoggingTenantAuditSink> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);

        LogAuditEvent(
            _logger,
            auditEvent.EventType,
            auditEvent.Outcome,
            auditEvent.TenantId?.ToString(),
            auditEvent.ActorId ?? "anonymous",
            auditEvent.CorrelationId,
            auditEvent.Reason,
            null);

        return ValueTask.CompletedTask;
    }
}
