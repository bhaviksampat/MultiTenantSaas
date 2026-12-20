using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Core.Options;

namespace MultiTenantSaas.Core.Auditing;

/// <summary>
/// Dispatches security audit events with SHA-256 tamper-evidence hash chaining and explicit
/// <see cref="AuditFailurePolicy"/> enforcement (ADR-004).
/// </summary>
public sealed class TenantAuditDispatcher : ITenantAuditDispatcher, IDisposable
{
    private static readonly Action<ILogger, string, Guid, Exception?> LogFailClosedFailure =
        LoggerMessage.Define<string, Guid>(
            LogLevel.Critical,
            new EventId(1001, nameof(LogFailClosedFailure)),
            "Fail-closed audit persistence failure for event {EventType} ({EventId}).");

    private static readonly Action<ILogger, string, Guid, int, Exception?> LogBufferedFailure =
        LoggerMessage.Define<string, Guid, int>(
            LogLevel.Critical,
            new EventId(1002, nameof(LogBufferedFailure)),
            "Audit persistence failed under BufferAndAlert policy for event {EventType} ({EventId}). Buffered count: {BufferedCount}.");

    private readonly ITenantAuditSink _sink;
    private readonly MultiTenantSaasCoreOptions _options;
    private readonly ILogger<TenantAuditDispatcher> _logger;
    private readonly SemaphoreSlim _chainLock = new(1, 1);
    private readonly ConcurrentQueue<TenantAuditEvent> _buffer = new();
    private string? _lastHash;

    public TenantAuditDispatcher(
        ITenantAuditSink sink,
        IOptions<MultiTenantSaasCoreOptions> options,
        ILogger<TenantAuditDispatcher> logger)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _sink = sink;
        _options = options.Value;
        _logger = logger;
    }

    public int BufferedCount => _buffer.Count;

    public async ValueTask DispatchAsync(
        TenantAuditEvent auditEvent,
        AuditFailurePolicy? overridePolicy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);

        var policy = overridePolicy ?? _options.AuditFailurePolicy;
        TenantAuditEvent chained;

        await _chainLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previousHash = _lastHash ?? "GENESIS";
            var eventHash = ComputeHash(auditEvent, previousHash);
            chained = auditEvent with
            {
                PreviousEventHash = previousHash,
                EventHash = eventHash
            };
            _lastHash = eventHash;
        }
        finally
        {
            _chainLock.Release();
        }

        try
        {
            await _sink.WriteAsync(chained, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (policy == AuditFailurePolicy.FailClosed)
        {
            LogFailClosedFailure(_logger, chained.EventType, chained.EventId, ex);
            throw new TenantAuditPersistenceException($"Failed to persist audit event '{chained.EventType}'.", ex);
        }
        catch (Exception ex)
        {
            while (_buffer.Count >= _options.MaxAuditBufferSize && _buffer.TryDequeue(out _))
            {
                // Bound memory even under prolonged sink outage.
            }

            _buffer.Enqueue(chained);
            LogBufferedFailure(_logger, chained.EventType, chained.EventId, _buffer.Count, ex);
        }
    }

    public void Dispose() => _chainLock.Dispose();

    private static string ComputeHash(TenantAuditEvent evt, string previousHash)
    {
        var canonical = string.Join(
            '|',
            previousHash,
            evt.EventId.ToString("D"),
            evt.EventType,
            evt.OccurredAtUtc.ToString("O"),
            evt.TenantId?.ToString() ?? string.Empty,
            evt.ActorId ?? string.Empty,
            evt.CorrelationId,
            evt.Outcome,
            evt.Reason);

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }
}
