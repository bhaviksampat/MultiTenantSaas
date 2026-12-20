using System.Globalization;
using System.Text.Json;
using Demo.ControlPlane.Web.Auditing;
using Demo.ControlPlane.Web.Data;
using Demo.ControlPlane.Web.Security;
using Microsoft.EntityFrameworkCore;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Core.Lifecycle;

namespace Demo.ControlPlane.Web.Services;

public sealed record TenantDto(
    Guid TenantId,
    string Slug,
    string DisplayName,
    string Status,
    string IsolationMode,
    string Tier,
    long MetadataVersion,
    string? SchemaName,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<string> AllowedNextTransitions,
    bool AllowsReads,
    bool AllowsWrites,
    bool AllowsBackgroundJobs);

public sealed record ProvisionRequest(
    string Slug,
    string DisplayName,
    string IsolationMode,
    string Tier,
    string IdempotencyKey);

public sealed record TransitionRequest(
    string TargetStatus,
    long ExpectedVersion,
    string Reason);

public sealed record IssueBypassRequest(
    string Reason,
    int DurationMinutes,
    IReadOnlyList<Guid> TargetTenantIds);

public sealed record UseBypassRequest(
    Guid TargetTenantId,
    string Operation);

public sealed class ControlPlaneConflictException(string message) : Exception(message);

public sealed class ControlPlaneService(
    ControlPlaneDbContext db,
    ITenantIdGenerator idGenerator,
    IAuditHeadAnchorProvider anchorProvider,
    ControlPlaneRuntimeState runtimeState,
    TimeProvider timeProvider,
    IConfiguration configuration)
{
    private readonly string[] _webhookTargets = configuration.GetSection("ControlPlane:WebhookTargets").Get<string[]>()
        ?? ["http://localhost:5200/internal/tenant-events/invalidate", "http://localhost:5300/internal/tenant-events/invalidate"];

    public async Task SeedIfEmptyAsync(CancellationToken cancellationToken = default)
    {
        if (await db.Tenants.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        var seed = new[]
        {
            (Guid.Parse("01950000-0000-7000-8000-000000000001"), "acme-corp", "Acme Corporation", TenantStatus.Active, IsolationMode.SchemaPerTenant, "enterprise"),
            (Guid.Parse("01950000-0000-7000-8000-000000000002"), "northstar-io", "Northstar Labs", TenantStatus.Active, IsolationMode.SharedDatabase, "pro"),
            (Guid.Parse("01950000-0000-7000-8000-000000000003"), "zenith-labs", "Zenith Analytics", TenantStatus.ReadOnly, IsolationMode.SharedDatabase, "starter"),
            (Guid.Parse("01950000-0000-7000-8000-000000000004"), "paused-co", "Paused Retail Ltd", TenantStatus.Suspended, IsolationMode.SharedDatabase, "starter"),
            (Guid.Parse("01950000-0000-7000-8000-000000000005"), "archived-co", "Archived Legacy Inc", TenantStatus.Archived, IsolationMode.SharedDatabase, "starter")
        };

        await runtimeState.AuditWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            string? chainHead = null;
            foreach (var (seedId, slugRaw, displayName, status, isolation, tier) in seed)
            {
                var slug = TenantSlug.Parse(slugRaw, CultureInfo.InvariantCulture);
                var record = new TenantRecord
                {
                    TenantId = seedId,
                    Slug = slug.Value,
                    DisplayName = displayName,
                    Status = status.ToString(),
                    IsolationMode = isolation.ToString(),
                    Tier = tier,
                    MetadataVersion = 1,
                    SchemaName = isolation == IsolationMode.SchemaPerTenant ? $"t_{slug.Value.Replace('-', '_')}" : null,
                    UpdatedAtUtc = now
                };
                db.Tenants.Add(record);
                var appended = await AppendAuditInTransactionAsync(
                    "controlplane.tenant.seeded",
                    record.TenantId,
                    "system-bootstrap",
                    $"seed-{slug.Value}",
                    "Allowed",
                    $"Seeded demo tenant '{slug.Value}' in status '{status}'.",
                    null,
                    chainHead,
                    cancellationToken).ConfigureAwait(false);
                chainHead = appended.EventHash;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            await AnchorLatestHeadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            runtimeState.AuditWriteGate.Release();
        }
    }

    public async Task<IReadOnlyList<TenantDto>> ListTenantsAsync(CancellationToken cancellationToken = default)
    {
        var records = await db.Tenants.AsNoTracking().OrderBy(t => t.Slug).ToListAsync(cancellationToken).ConfigureAwait(false);
        return records.Select(ToDto).ToList();
    }

    public async Task<TenantDto?> GetTenantAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var record = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.TenantId == tenantId, cancellationToken).ConfigureAwait(false);
        return record is null ? null : ToDto(record);
    }

    public async Task<(TenantDto Tenant, bool WasReplay)> ProvisionAsync(
        ProvisionRequest request,
        string actorId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.IdempotencyKey);

        var slug = TenantSlug.Parse(request.Slug, CultureInfo.InvariantCulture);
        if (!Enum.TryParse<IsolationMode>(request.IsolationMode, ignoreCase: true, out var isolationMode))
        {
            throw new FormatException($"Invalid IsolationMode '{request.IsolationMode}'.");
        }

        await runtimeState.AuditWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existingIdem = await db.IdempotencyRecords.AsNoTracking()
                .FirstOrDefaultAsync(i => i.IdempotencyKey == request.IdempotencyKey, cancellationToken)
                .ConfigureAwait(false);

            if (existingIdem is not null)
            {
                var existingTenant = await db.Tenants.AsNoTracking()
                    .FirstAsync(t => t.TenantId == existingIdem.TenantId, cancellationToken)
                    .ConfigureAwait(false);
                return (ToDto(existingTenant), true);
            }

            if (await db.Tenants.AsNoTracking().AnyAsync(t => t.Slug == slug.Value, cancellationToken).ConfigureAwait(false))
            {
                throw new ControlPlaneConflictException($"Tenant slug '{slug.Value}' already exists.");
            }

            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var now = timeProvider.GetUtcNow();
            var id = idGenerator.NewId();
            var pending = new TenantMetadata(
                id,
                slug,
                request.DisplayName.Trim(),
                TenantStatus.Pending,
                isolationMode,
                request.Tier.Trim().ToLowerInvariant(),
                MetadataVersion: 1,
                new TenantStorageDescriptor(isolationMode, SchemaName: isolationMode == IsolationMode.SchemaPerTenant ? $"t_{slug.Value.Replace('-', '_')}" : null),
                now);

            var provisioning = TenantLifecycleStateMachine.Transition(pending, TenantStatus.Provisioning, 1, now);
            var active = TenantLifecycleStateMachine.Transition(provisioning, TenantStatus.Active, 2, now);

            var record = new TenantRecord
            {
                TenantId = active.TenantId.Value,
                Slug = active.TenantSlug.Value,
                DisplayName = active.DisplayName,
                Status = active.Status.ToString(),
                IsolationMode = active.IsolationMode.ToString(),
                Tier = active.Tier,
                MetadataVersion = active.MetadataVersion,
                SchemaName = active.Storage.SchemaName,
                UpdatedAtUtc = active.UpdatedAtUtc
            };

            db.Tenants.Add(record);
            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                IdempotencyKey = request.IdempotencyKey.Trim(),
                TenantId = record.TenantId,
                CreatedAtUtc = now
            });

            EnqueueInvalidationOutbox(record, "tenant.provisioned", now);

            await AppendAuditInTransactionAsync(
                "controlplane.tenant.provisioned",
                record.TenantId,
                actorId,
                request.IdempotencyKey,
                "Allowed",
                $"Provisioned tenant '{record.Slug}' ({record.Tier}, {record.IsolationMode}).",
                new Dictionary<string, string> { ["metadataVersion"] = record.MetadataVersion.ToString(CultureInfo.InvariantCulture) },
                cancellationToken).ConfigureAwait(false);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            await AnchorLatestHeadAsync(cancellationToken).ConfigureAwait(false);

            return (ToDto(record), false);
        }
        finally
        {
            runtimeState.AuditWriteGate.Release();
        }
    }

    public async Task<TenantDto> TransitionStatusAsync(
        Guid tenantId,
        TransitionRequest request,
        string actorId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.TryParse<TenantStatus>(request.TargetStatus, ignoreCase: true, out var targetStatus))
        {
            throw new FormatException($"Unknown TenantStatus '{request.TargetStatus}'.");
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new ArgumentException("A non-empty reason is required for lifecycle transitions.", nameof(request));
        }

        await runtimeState.AuditWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var record = await db.Tenants.FirstOrDefaultAsync(t => t.TenantId == tenantId, cancellationToken).ConfigureAwait(false)
                ?? throw new TenantResolutionException("tenant.unknown", $"Tenant '{tenantId}' was not found.");

            var currentStatus = Enum.Parse<TenantStatus>(record.Status);
            var currentMeta = ToMetadata(record, currentStatus);

            if (currentMeta.MetadataVersion != request.ExpectedVersion)
            {
                throw new ControlPlaneConflictException(
                    $"Version conflict for tenant '{record.Slug}': expected v{request.ExpectedVersion}, current is v{currentMeta.MetadataVersion}.");
            }

            // Use ACTUAL TenantLifecycleStateMachine & TenantLifecyclePolicy from the NuGet package!
            var updatedMeta = TenantLifecycleStateMachine.Transition(currentMeta, targetStatus, request.ExpectedVersion, timeProvider.GetUtcNow());

            record.Status = updatedMeta.Status.ToString();
            record.MetadataVersion = updatedMeta.MetadataVersion;
            record.UpdatedAtUtc = updatedMeta.UpdatedAtUtc;

            EnqueueInvalidationOutbox(record, "tenant.status_changed", updatedMeta.UpdatedAtUtc);

            await AppendAuditInTransactionAsync(
                "controlplane.tenant.status_changed",
                record.TenantId,
                actorId,
                correlationId,
                "Allowed",
                $"{currentStatus} -> {targetStatus}: {request.Reason.Trim()}",
                new Dictionary<string, string>
                {
                    ["from"] = currentStatus.ToString(),
                    ["to"] = targetStatus.ToString(),
                    ["metadataVersion"] = record.MetadataVersion.ToString(CultureInfo.InvariantCulture)
                },
                cancellationToken).ConfigureAwait(false);

            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                throw new ControlPlaneConflictException($"Concurrent lifecycle modification detected for tenant '{record.Slug}': {ex.Message}");
            }

            await AnchorLatestHeadAsync(cancellationToken).ConfigureAwait(false);
            return ToDto(record);
        }
        finally
        {
            runtimeState.AuditWriteGate.Release();
        }
    }

    public async Task<BypassGrantRecord> IssueBypassAsync(
        IssueBypassRequest request,
        string actorId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new TenantBypassDeniedException("bypass.reason_required", "Break-glass bypass requires a non-empty reason.");
        }

        if (request.TargetTenantIds is null || request.TargetTenantIds.Count == 0)
        {
            throw new TenantBypassDeniedException("bypass.scope_required", "Break-glass bypass must specify at least one explicit target tenant.");
        }

        if (request.DurationMinutes is <= 0 or > 30)
        {
            throw new TenantBypassDeniedException("bypass.invalid_duration", "Break-glass bypass duration must be between 1 and 30 minutes.");
        }

        await runtimeState.AuditWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var now = timeProvider.GetUtcNow();
            var grant = new BypassGrantRecord
            {
                GrantId = Guid.CreateVersion7(),
                ActorId = actorId,
                Reason = request.Reason.Trim(),
                TargetTenantIdsJson = JsonSerializer.Serialize(request.TargetTenantIds.Distinct().ToArray()),
                IssuedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(request.DurationMinutes)
            };

            db.BypassGrants.Add(grant);

            await AppendAuditInTransactionAsync(
                "controlplane.bypass.issued",
                request.TargetTenantIds[0],
                actorId,
                correlationId,
                "Allowed",
                grant.Reason,
                new Dictionary<string, string>
                {
                    ["grantId"] = grant.GrantId.ToString("D"),
                    ["expiresAtUtc"] = grant.ExpiresAtUtc.ToString("O"),
                    ["scopeCount"] = request.TargetTenantIds.Distinct().Count().ToString(CultureInfo.InvariantCulture)
                },
                cancellationToken).ConfigureAwait(false);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            await AnchorLatestHeadAsync(cancellationToken).ConfigureAwait(false);
            return grant;
        }
        finally
        {
            runtimeState.AuditWriteGate.Release();
        }
    }

    public async Task<BypassGrantRecord> RevokeBypassAsync(
        Guid grantId,
        string actorId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        await runtimeState.AuditWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var grant = await db.BypassGrants.FirstOrDefaultAsync(g => g.GrantId == grantId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Bypass grant '{grantId}' not found.");

            grant.RevokedAtUtc = timeProvider.GetUtcNow();
            grant.RevokedBy = actorId;

            await AppendAuditInTransactionAsync(
                "controlplane.bypass.revoked",
                null,
                actorId,
                correlationId,
                "Allowed",
                $"Revoked bypass grant '{grantId}'.",
                new Dictionary<string, string> { ["grantId"] = grantId.ToString("D") },
                cancellationToken).ConfigureAwait(false);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            await AnchorLatestHeadAsync(cancellationToken).ConfigureAwait(false);
            return grant;
        }
        finally
        {
            runtimeState.AuditWriteGate.Release();
        }
    }

    public async Task<BypassGrantRecord> UseBypassAsync(
        Guid grantId,
        UseBypassRequest request,
        string actorId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await runtimeState.AuditWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var grant = await db.BypassGrants.FirstOrDefaultAsync(g => g.GrantId == grantId, cancellationToken).ConfigureAwait(false)
                ?? throw new TenantBypassDeniedException("bypass.not_found", $"Bypass grant '{grantId}' not found.");

            var now = timeProvider.GetUtcNow();
            if (grant.RevokedAtUtc is not null)
            {
                throw new TenantBypassDeniedException("bypass.revoked", $"Bypass grant '{grantId}' has been revoked.");
            }

            if (now >= grant.ExpiresAtUtc)
            {
                throw new TenantBypassDeniedException("bypass.expired", $"Bypass grant '{grantId}' expired at {grant.ExpiresAtUtc:O}.");
            }

            var targets = JsonSerializer.Deserialize<Guid[]>(grant.TargetTenantIdsJson) ?? [];
            if (!targets.Contains(request.TargetTenantId))
            {
                throw new TenantBypassDeniedException("bypass.target_out_of_scope", $"Bypass grant '{grantId}' is not scoped for tenant '{request.TargetTenantId}'.");
            }

            grant.UseCount++;

            await AppendAuditInTransactionAsync(
                "controlplane.bypass.used",
                request.TargetTenantId,
                actorId,
                correlationId,
                "Allowed",
                $"Break-glass used for operation '{request.Operation}' (use #{grant.UseCount}).",
                new Dictionary<string, string>
                {
                    ["grantId"] = grantId.ToString("D"),
                    ["useCount"] = grant.UseCount.ToString(CultureInfo.InvariantCulture)
                },
                cancellationToken).ConfigureAwait(false);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            await AnchorLatestHeadAsync(cancellationToken).ConfigureAwait(false);
            return grant;
        }
        finally
        {
            runtimeState.AuditWriteGate.Release();
        }
    }

    public async Task TryAppendSystemAuditAsync(
        string eventType,
        Guid? tenantId,
        string correlationId,
        string outcome,
        string reason,
        CancellationToken cancellationToken = default)
    {
        await runtimeState.AuditWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (runtimeState.SimulateAuditOutage)
            {
                return;
            }

            await AppendAuditInTransactionAsync(eventType, tenantId, "system-outbox", correlationId, outcome, reason, null, cancellationToken)
                .ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await AnchorLatestHeadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            runtimeState.AuditWriteGate.Release();
        }
    }

    private void EnqueueInvalidationOutbox(TenantRecord record, string eventType, DateTimeOffset now)
    {
        var payload = JsonSerializer.Serialize(new
        {
            tenantId = record.TenantId,
            slug = record.Slug,
            status = record.Status,
            metadataVersion = record.MetadataVersion,
            eventType,
            occurredAtUtc = now
        });

        foreach (var targetUrl in _webhookTargets)
        {
            db.OutboxMessages.Add(new OutboxMessageRecord
            {
                Id = Guid.CreateVersion7(),
                TenantId = record.TenantId,
                MetadataVersion = record.MetadataVersion,
                EventType = eventType,
                TargetUrl = targetUrl,
                PayloadJson = payload,
                Nonce = Guid.NewGuid().ToString("N"),
                Status = "Pending",
                AttemptCount = 0,
                MaxAttempts = 3,
                NextAttemptAtUtc = now,
                CreatedAtUtc = now
            });
        }
    }

    private async Task<AuditEntryRecord> AppendAuditInTransactionAsync(
        string eventType,
        Guid? tenantId,
        string actorId,
        string correlationId,
        string outcome,
        string reason,
        Dictionary<string, string>? metadata,
        CancellationToken cancellationToken) =>
        await AppendAuditInTransactionAsync(eventType, tenantId, actorId, correlationId, outcome, reason, metadata, null, cancellationToken)
            .ConfigureAwait(false);

    private async Task<AuditEntryRecord> AppendAuditInTransactionAsync(
        string eventType,
        Guid? tenantId,
        string actorId,
        string correlationId,
        string outcome,
        string reason,
        Dictionary<string, string>? metadata,
        string? knownPreviousHash,
        CancellationToken cancellationToken)
    {
        if (runtimeState.SimulateAuditOutage)
        {
            throw new TenantAuditPersistenceException("Simulated durable audit store outage — protected operation aborted (FailClosed).");
        }

        var prevHash = knownPreviousHash;
        if (prevHash is null)
        {
            var last = await db.AuditEntries
                .OrderByDescending(e => e.SequenceNumber)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            prevHash = last?.EventHash ?? AuditChainCrypto.GenesisHash;
        }

        var entry = new AuditEntryRecord
        {
            EventId = Guid.CreateVersion7(),
            EventType = eventType,
            OccurredAtUtc = timeProvider.GetUtcNow(),
            TenantId = tenantId,
            ActorId = actorId,
            CorrelationId = correlationId,
            Outcome = outcome,
            Reason = reason,
            MetadataJson = metadata is null ? null : JsonSerializer.Serialize(metadata),
            PreviousEventHash = prevHash,
            EventHash = string.Empty
        };

        entry.EventHash = AuditChainCrypto.ComputeHash(entry, prevHash);
        db.AuditEntries.Add(entry);
        return entry;
    }

    private async Task AnchorLatestHeadAsync(CancellationToken cancellationToken)
    {
        var head = await db.AuditEntries.AsNoTracking()
            .OrderByDescending(e => e.SequenceNumber)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (head is not null)
        {
            await anchorProvider.RecordHeadAsync(head.SequenceNumber, head.EventHash, cancellationToken).ConfigureAwait(false);
        }
    }

    private static TenantMetadata ToMetadata(TenantRecord record, TenantStatus status) =>
        new(
            TenantId.From(record.TenantId),
            TenantSlug.Parse(record.Slug, CultureInfo.InvariantCulture),
            record.DisplayName,
            status,
            Enum.Parse<IsolationMode>(record.IsolationMode),
            record.Tier,
            record.MetadataVersion,
            new TenantStorageDescriptor(Enum.Parse<IsolationMode>(record.IsolationMode), SchemaName: record.SchemaName),
            record.UpdatedAtUtc);

    public static TenantDto ToDto(TenantRecord record)
    {
        var status = Enum.Parse<TenantStatus>(record.Status);
        var next = TenantLifecyclePolicy.GetAllowedTransitions(status)
            .Select(s => s.ToString())
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        return new TenantDto(
            record.TenantId,
            record.Slug,
            record.DisplayName,
            record.Status,
            record.IsolationMode,
            record.Tier,
            record.MetadataVersion,
            record.SchemaName,
            record.UpdatedAtUtc,
            next,
            TenantLifecyclePolicy.AllowsReads(status),
            TenantLifecyclePolicy.AllowsWrites(status),
            TenantLifecyclePolicy.AllowsBackgroundJobs(status));
    }
}
