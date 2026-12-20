using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demo.ControlPlane.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Demo.ControlPlane.Web.Auditing;

public sealed record AuditHeadAnchor(long SequenceNumber, string EventHash, DateTimeOffset AnchoredAtUtc, string ProviderName, bool IsExternalTrustBoundary);

/// <summary>
/// Independently configurable provider for anchoring the latest SHA-256 audit chain head.
/// Production deployments MUST back this with an independent write-once store (e.g., Azure Immutable Blob,
/// AWS QLDB / S3 Object Lock, or an RFC 3161 TSA) rather than a file writable by the DB process.
/// </summary>
public interface IAuditHeadAnchorProvider
{
    string ProviderName { get; }
    bool IsExternalTrustBoundary { get; }
    Task RecordHeadAsync(long sequenceNumber, string eventHash, CancellationToken cancellationToken = default);
    Task<AuditHeadAnchor?> GetAnchoredHeadAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Development demonstration anchor provider writing to a local file.
/// NOT an independent trust boundary — an attacker with host write access can rewrite both DB and file.
/// </summary>
public sealed class DevFileAuditHeadAnchorProvider : IAuditHeadAnchorProvider, IDisposable
{
    private readonly string _anchorFilePath;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _fileLock = new(1, 1);

    public DevFileAuditHeadAnchorProvider(string anchorFilePath, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(anchorFilePath);
        _anchorFilePath = anchorFilePath;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string ProviderName => "dev-local-file (DEV DEMO ONLY — not an independent trust boundary)";
    public bool IsExternalTrustBoundary => false;

    public void Dispose() => _fileLock.Dispose();

    public async Task RecordHeadAsync(long sequenceNumber, string eventHash, CancellationToken cancellationToken = default)
    {
        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var anchor = new AuditHeadAnchor(sequenceNumber, eventHash, _timeProvider.GetUtcNow(), ProviderName, IsExternalTrustBoundary);
            var json = JsonSerializer.Serialize(anchor);
            await File.WriteAllTextAsync(_anchorFilePath, json, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<AuditHeadAnchor?> GetAnchoredHeadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_anchorFilePath))
        {
            return null;
        }

        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = await File.ReadAllTextAsync(_anchorFilePath, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<AuditHeadAnchor>(json);
        }
        finally
        {
            _fileLock.Release();
        }
    }
}

public sealed record AuditChainVerificationResult(
    bool IsValid,
    int TotalRecords,
    long? LatestSequenceNumber,
    string? LatestHash,
    AuditHeadAnchor? AnchoredHead,
    string? FailureType,
    string Message);

public static class AuditChainCrypto
{
    public const string GenesisHash = "GENESIS";

    public static string ComputeHash(AuditEntryRecord entry, string previousHash)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var canonical = string.Join(
            '|',
            previousHash,
            entry.EventId.ToString("D"),
            entry.EventType,
            entry.OccurredAtUtc.ToUniversalTime().ToString("O"),
            entry.TenantId?.ToString("D") ?? string.Empty,
            entry.ActorId,
            entry.CorrelationId,
            entry.Outcome,
            entry.Reason,
            entry.MetadataJson ?? string.Empty);

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}

public sealed class SqliteTenantAuditSink(
    IServiceScopeFactory scopeFactory,
    Demo.ControlPlane.Web.Security.ControlPlaneRuntimeState runtimeState,
    IAuditHeadAnchorProvider anchorProvider) : MultiTenantSaas.Abstractions.Auditing.ITenantAuditSink
{
    public async ValueTask WriteAsync(
        MultiTenantSaas.Abstractions.Auditing.TenantAuditEvent auditEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);

        await runtimeState.AuditWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (runtimeState.SimulateAuditOutage)
            {
                throw new MultiTenantSaas.Abstractions.Exceptions.TenantAuditPersistenceException(
                    "Simulated durable audit store outage.");
            }

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var last = await db.AuditEntries
                .OrderByDescending(e => e.SequenceNumber)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            var prevHash = last?.EventHash ?? AuditChainCrypto.GenesisHash;
            var entry = new AuditEntryRecord
            {
                EventId = auditEvent.EventId,
                EventType = auditEvent.EventType,
                OccurredAtUtc = auditEvent.OccurredAtUtc,
                TenantId = auditEvent.TenantId?.Value,
                ActorId = auditEvent.ActorId ?? "system",
                CorrelationId = auditEvent.CorrelationId,
                Outcome = auditEvent.Outcome,
                Reason = auditEvent.Reason,
                MetadataJson = auditEvent.Metadata is null ? null : JsonSerializer.Serialize(auditEvent.Metadata),
                PreviousEventHash = prevHash,
                EventHash = string.Empty
            };

            entry.EventHash = AuditChainCrypto.ComputeHash(entry, prevHash);
            db.AuditEntries.Add(entry);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await anchorProvider.RecordHeadAsync(entry.SequenceNumber, entry.EventHash, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            runtimeState.AuditWriteGate.Release();
        }
    }
}

public sealed class AuditChainVerifier(IAuditHeadAnchorProvider anchorProvider)
{
    public async Task<AuditChainVerificationResult> VerifyAsync(
        ControlPlaneDbContext db,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        var entries = await db.AuditEntries
            .AsNoTracking()
            .OrderBy(e => e.SequenceNumber)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var anchor = await anchorProvider.GetAnchoredHeadAsync(cancellationToken).ConfigureAwait(false);

        if (entries.Count == 0)
        {
            if (anchor is not null && anchor.SequenceNumber > 0)
            {
                return new AuditChainVerificationResult(
                    IsValid: false,
                    TotalRecords: 0,
                    LatestSequenceNumber: null,
                    LatestHash: null,
                    AnchoredHead: anchor,
                    FailureType: "truncated",
                    Message: $"Audit table is empty, but external anchor expects sequence #{anchor.SequenceNumber}.");
            }

            return new AuditChainVerificationResult(true, 0, null, null, anchor, null, "Audit chain is empty (valid genesis state).");
        }

        long expectedSeq = 1;
        var expectedPrevHash = AuditChainCrypto.GenesisHash;

        foreach (var entry in entries)
        {
            if (entry.SequenceNumber != expectedSeq)
            {
                return new AuditChainVerificationResult(
                    false,
                    entries.Count,
                    entries[^1].SequenceNumber,
                    entries[^1].EventHash,
                    anchor,
                    "missing_or_reordered",
                    $"Expected sequence #{expectedSeq} but found #{entry.SequenceNumber} (gap or deletion detected).");
            }

            if (!string.Equals(entry.PreviousEventHash, expectedPrevHash, StringComparison.Ordinal))
            {
                return new AuditChainVerificationResult(
                    false,
                    entries.Count,
                    entries[^1].SequenceNumber,
                    entries[^1].EventHash,
                    anchor,
                    "reordered_or_broken_link",
                    $"Sequence #{entry.SequenceNumber} previous hash does not match sequence #{expectedSeq - 1}.");
            }

            var recomputed = AuditChainCrypto.ComputeHash(entry, expectedPrevHash);
            if (!string.Equals(entry.EventHash, recomputed, StringComparison.Ordinal))
            {
                return new AuditChainVerificationResult(
                    false,
                    entries.Count,
                    entries[^1].SequenceNumber,
                    entries[^1].EventHash,
                    anchor,
                    "modified",
                    $"Sequence #{entry.SequenceNumber} hash mismatch — record content was modified.");
            }

            expectedPrevHash = entry.EventHash;
            expectedSeq++;
        }

        var latest = entries[^1];
        if (anchor is not null)
        {
            if (latest.SequenceNumber < anchor.SequenceNumber)
            {
                return new AuditChainVerificationResult(
                    false,
                    entries.Count,
                    latest.SequenceNumber,
                    latest.EventHash,
                    anchor,
                    "truncated",
                    $"Audit chain truncated: DB head is #{latest.SequenceNumber} but anchor expects #{anchor.SequenceNumber}.");
            }

            var anchoredEntry = entries.FirstOrDefault(e => e.SequenceNumber == anchor.SequenceNumber);
            if (anchoredEntry is null || !string.Equals(anchoredEntry.EventHash, anchor.EventHash, StringComparison.Ordinal))
            {
                return new AuditChainVerificationResult(
                    false,
                    entries.Count,
                    latest.SequenceNumber,
                    latest.EventHash,
                    anchor,
                    "anchor_mismatch",
                    $"Sequence #{anchor.SequenceNumber} does not match anchored hash — possible full-chain rewrite.");
            }
        }

        return new AuditChainVerificationResult(
            true,
            entries.Count,
            latest.SequenceNumber,
            latest.EventHash,
            anchor,
            null,
            $"Tamper-evident chain INTACT across {entries.Count} records (head #{latest.SequenceNumber}).");
    }
}
