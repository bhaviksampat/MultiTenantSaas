using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demo.Inventory.Web.Data;
using Demo.Inventory.Web.Domain;
using Microsoft.EntityFrameworkCore;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.AspNetCore.Authorization;
using MultiTenantSaas.AspNetCore.Endpoints;
using MultiTenantSaas.BackgroundJobs;
using MultiTenantSaas.Caching;
using MultiTenantSaas.Core.Context;

namespace Demo.Inventory.Web.Integration;

public sealed class InventoryRuntimeState
{
    public const string JwtIssuer = "https://stockflow.demo.local";
    public const string JwtAudience = "stockflow-data-plane-api";

    public byte[] JwtSigningKey { get; } = RandomNumberGenerator.GetBytes(32);
    public byte[] WebhookSigningKey { get; }
    public bool StrictAuthoritativeStateCheck { get; set; }
    public string? ControlPlaneBaseUrl { get; set; }

    public InventoryRuntimeState(string? webhookSecret, bool strictMode, string? controlPlaneBaseUrl)
    {
        WebhookSigningKey = string.IsNullOrWhiteSpace(webhookSecret)
            ? RandomNumberGenerator.GetBytes(32)
            : Encoding.UTF8.GetBytes(webhookSecret);
        StrictAuthoritativeStateCheck = strictMode;
        ControlPlaneBaseUrl = controlPlaneBaseUrl;
    }
}

public static class InventoryHmacHelper
{
    public const string TimestampHeader = "X-MT-Timestamp";
    public const string NonceHeader = "X-MT-Nonce";
    public const string SignatureHeader = "X-MT-Signature";

    public static string ComputeSignature(byte[] key, string method, string path, string timestamp, string nonce, ReadOnlySpan<byte> bodyBytes)
    {
        var bodyHash = Convert.ToHexStringLower(SHA256.HashData(bodyBytes));
        var canonical = $"{method.ToUpperInvariant()}\n{path}\n{timestamp}\n{nonce}\n{bodyHash}";
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonical)));
    }

    public static bool VerifySignature(
        byte[] key,
        string method,
        string path,
        string timestamp,
        string nonce,
        ReadOnlySpan<byte> bodyBytes,
        string providedSignature,
        TimeSpan maxClockSkew,
        DateTimeOffset utcNow,
        out string? reason)
    {
        reason = null;
        if (!DateTimeOffset.TryParse(timestamp, null, DateTimeStyles.RoundtripKind, out var ts))
        {
            reason = "Invalid webhook timestamp.";
            return false;
        }

        if ((utcNow - ts).Duration() > maxClockSkew)
        {
            reason = "Webhook timestamp outside allowed skew.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(nonce) || string.IsNullOrWhiteSpace(providedSignature))
        {
            reason = "Missing nonce or signature.";
            return false;
        }

        var expected = Encoding.ASCII.GetBytes(ComputeSignature(key, method, path, timestamp, nonce, bodyBytes));
        var provided = Encoding.ASCII.GetBytes(providedSignature.Trim().ToLowerInvariant());
        if (expected.Length != provided.Length || !CryptographicOperations.FixedTimeEquals(expected, provided))
        {
            reason = "HMAC signature mismatch.";
            return false;
        }

        return true;
    }
}

public sealed record AuthoritativeTenantState(
    bool Reachable,
    TenantStatus Status,
    long MetadataVersion,
    string? Error);

public sealed class AuthoritativeTenantVerifier(
    IHttpClientFactory httpClientFactory,
    IServiceScopeFactory scopeFactory,
    ITenantMetadataCache metadataCache,
    ITenantCache tenantCache,
    InventoryRuntimeState runtimeState,
    TimeProvider timeProvider)
{
    public async Task<AuthoritativeTenantState> GetAuthoritativeStateAsync(TenantId tenantId, CancellationToken ct)
    {
        if (!runtimeState.StrictAuthoritativeStateCheck || string.IsNullOrWhiteSpace(runtimeState.ControlPlaneBaseUrl))
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
            var local = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.TenantId == tenantId.Value, ct).ConfigureAwait(false);
            if (local is null)
            {
                return new AuthoritativeTenantState(false, TenantStatus.Failed, 0, "Tenant not found.");
            }

            return new AuthoritativeTenantState(true, Enum.Parse<TenantStatus>(local.Status), local.MetadataVersion, null);
        }

        try
        {
            var baseUrl = runtimeState.ControlPlaneBaseUrl.TrimEnd('/');
            var path = $"/internal/tenants/{tenantId.Value:D}/state";
            var ts = timeProvider.GetUtcNow().ToUniversalTime().ToString("O");
            var nonce = Guid.NewGuid().ToString("N");
            var sig = InventoryHmacHelper.ComputeSignature(runtimeState.WebhookSigningKey, "GET", path, ts, nonce, []);

            var client = httpClientFactory.CreateClient("controlplane-state");
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri($"{baseUrl}{path}"));
            req.Headers.Add(InventoryHmacHelper.TimestampHeader, ts);
            req.Headers.Add(InventoryHmacHelper.NonceHeader, nonce);
            req.Headers.Add(InventoryHmacHelper.SignatureHeader, sig);

            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new AuthoritativeTenantState(false, TenantStatus.Failed, 0, $"Control Plane returned HTTP {(int)resp.StatusCode}.");
            }

            var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct).ConfigureAwait(false);
            var statusStr = doc.GetProperty("status").GetString() ?? "";
            var version = doc.GetProperty("metadataVersion").GetInt64();
            if (!Enum.TryParse<TenantStatus>(statusStr, ignoreCase: true, out var status))
            {
                return new AuthoritativeTenantState(false, TenantStatus.Failed, 0, "Invalid tenant status from Control Plane.");
            }

            // Sync local mirror immediately when authoritative version advances.
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
                var local = await db.Tenants.FirstOrDefaultAsync(t => t.TenantId == tenantId.Value, ct).ConfigureAwait(false);
                if (local is not null && version > local.MetadataVersion)
                {
                    local.Status = status.ToString();
                    local.MetadataVersion = version;
                    local.UpdatedAtUtc = timeProvider.GetUtcNow();
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    metadataCache.Invalidate(tenantId, TenantSlug.Parse(local.Slug, CultureInfo.InvariantCulture));
                    tenantCache.InvalidateTenant(tenantId);
                }
            }

            return new AuthoritativeTenantState(true, status, version, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException)
        {
            return new AuthoritativeTenantState(false, TenantStatus.Failed, 0, ex.Message);
        }
    }
}

public sealed record RestockJobPayload(string Sku, int Delta);

public sealed record EnqueueJobResult(bool Accepted, bool SkippedDuplicate, string Outcome, DurableJobRecord Job);

public sealed record FanOutTenantOutcome(Guid TenantId, string Slug, string Outcome, string Detail);

public sealed record FanOutReport(
    int Executed,
    int SkippedReadOnly,
    int SkippedSuspended,
    int SkippedArchived,
    int FailedException,
    int FailedStaleMetadata,
    int Retried,
    IReadOnlyList<FanOutTenantOutcome> Details);

/// <summary>
/// Crash-safe durable job engine backed by SQLite UNIQUE(TenantId, IdempotencyKey) on BOTH
/// <c>DurableJobRecord</c> and domain <c>RestockOrder</c>. Always revalidates authoritative
/// Control Plane state at execution time — never trusts stale serialized envelopes.
/// </summary>
public sealed class DurableJobProcessor(
    IServiceScopeFactory scopeFactory,
    AuthoritativeTenantVerifier authoritativeVerifier,
    TimeProvider timeProvider) : IDisposable
{
    private readonly SemaphoreSlim _enqueueGate = new(1, 1);

    public void Dispose() => _enqueueGate.Dispose();

    public async Task<EnqueueJobResult> EnqueueRestockAsync(
        ITenantContext context,
        string sku,
        int delta,
        string idempotencyKey,
        string actorId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(sku);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        // Use REAL TenantWorkItemEnvelope from MultiTenantSaas.BackgroundJobs NuGet package!
        var envelope = TenantWorkItemEnvelope.Create(
            context,
            new RestockJobPayload(sku.Trim(), delta),
            idempotencyKey.Trim(),
            actorId,
            timeProvider);
        var envelopeJson = TenantWorkItemEnvelope.Serialize(envelope);

        await _enqueueGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();

            var existing = await db.Jobs.AsNoTracking()
                .FirstOrDefaultAsync(j => j.TenantId == context.TenantId.Value && j.IdempotencyKey == envelope.IdempotencyKey, ct)
                .ConfigureAwait(false);

            if (existing is not null)
            {
                return new EnqueueJobResult(false, true, "SkippedDuplicate", existing);
            }

            var record = new DurableJobRecord
            {
                Id = envelope.JobId,
                TenantId = envelope.TenantId.Value,
                IdempotencyKey = envelope.IdempotencyKey,
                EnqueuedMetadataVersion = envelope.MetadataVersion,
                CorrelationId = envelope.CorrelationId,
                ActorId = actorId,
                EnvelopeJson = envelopeJson,
                Status = "Pending",
                CreatedAtUtc = envelope.EnqueuedAtUtc
            };

            db.Jobs.Add(record);
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return new EnqueueJobResult(true, false, "Pending", record);
            }
            catch (DbUpdateException)
            {
                // Concurrent racing insert hit SQLite UNIQUE (TenantId, IdempotencyKey) constraint!
                db.ChangeTracker.Clear();
                var winner = await db.Jobs.AsNoTracking()
                    .FirstAsync(j => j.TenantId == context.TenantId.Value && j.IdempotencyKey == envelope.IdempotencyKey, ct)
                    .ConfigureAwait(false);
                return new EnqueueJobResult(false, true, "SkippedDuplicate", winner);
            }
        }
        finally
        {
            _enqueueGate.Release();
        }
    }

    public async Task<int> RecoverInterruptedJobsAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
        var interrupted = await db.Jobs
            .Where(j => j.Status == "Running")
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var job in interrupted)
        {
            job.Status = "Pending";
            job.LastError = "Recovered after restart/shutdown — scheduled for retry.";
        }

        if (interrupted.Count > 0)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return interrupted.Count;
    }

    public async Task<IReadOnlyList<DurableJobRecord>> ProcessPendingJobsAsync(CancellationToken ct = default)
    {
        List<Guid> pendingIds;
        using (var listScope = scopeFactory.CreateScope())
        {
            var db = listScope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
            pendingIds = await db.Jobs.AsNoTracking()
                .Where(j => j.Status == "Pending" || j.Status == "Retried")
                .Select(j => j.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        var results = new List<DurableJobRecord>();
        foreach (var jobId in pendingIds)
        {
            if (ct.IsCancellationRequested)
            {
                // Graceful shutdown: stop claiming new jobs; remaining stay Pending/Retried in DB!
                break;
            }

            var processed = await ProcessSingleJobAsync(jobId, ct).ConfigureAwait(false);
            if (processed is not null)
            {
                results.Add(processed);
            }
        }

        return results;
    }

    public async Task<DurableJobRecord?> ProcessSingleJobAsync(Guid jobId, CancellationToken ct)
    {
        using var platScope = scopeFactory.CreateScope();
        var platDb = platScope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
        var job = await platDb.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct).ConfigureAwait(false);
        if (job is null || job.Status is not ("Pending" or "Retried"))
        {
            return job;
        }

        // Deserialize and validate envelope against durable DB record (never blindly trust serialized fields).
        var envelope = TenantWorkItemEnvelope.Deserialize<RestockJobPayload>(job.EnvelopeJson);
        if (envelope.TenantId.Value != job.TenantId ||
            !string.Equals(envelope.IdempotencyKey, job.IdempotencyKey, StringComparison.Ordinal))
        {
            return await CompleteJobAsync(platDb, job, "FailedException", "Envelope identity mismatch / tampering detected.", ct).ConfigureAwait(false);
        }

        // Execution-time authoritative tenant state verification!
        var authState = await authoritativeVerifier.GetAuthoritativeStateAsync(envelope.TenantId, ct).ConfigureAwait(false);
        if (!authState.Reachable)
        {
            job.AttemptCount++;
            return await CompleteJobAsync(
                platDb,
                job,
                job.AttemptCount >= job.MaxAttempts ? "FailedException" : "Retried",
                $"Authoritative tenant state unreachable: {authState.Error}",
                ct).ConfigureAwait(false);
        }

        if (authState.MetadataVersion < envelope.MetadataVersion)
        {
            return await CompleteJobAsync(platDb, job, "FailedStaleMetadata", $"Authoritative v{authState.MetadataVersion} < envelope v{envelope.MetadataVersion}.", ct).ConfigureAwait(false);
        }

        if (authState.Status == TenantStatus.ReadOnly)
        {
            return await CompleteJobAsync(platDb, job, "SkippedReadOnly", "Tenant is ReadOnly at execution time.", ct).ConfigureAwait(false);
        }

        if (authState.Status is TenantStatus.Suspended or TenantStatus.Offboarding)
        {
            return await CompleteJobAsync(platDb, job, "SkippedSuspended", $"Tenant is '{authState.Status}' at execution time.", ct).ConfigureAwait(false);
        }

        if (authState.Status == TenantStatus.Archived)
        {
            return await CompleteJobAsync(platDb, job, "SkippedArchived", "Tenant is Archived at execution time.", ct).ConfigureAwait(false);
        }

        if (!TenantLifecyclePolicy.AllowsBackgroundJobs(authState.Status))
        {
            return await CompleteJobAsync(platDb, job, "FailedException", $"Tenant status '{authState.Status}' forbids background jobs.", ct).ConfigureAwait(false);
        }

        // Mark Running durably before business execution.
        job.Status = "Running";
        job.AttemptCount++;
        await platDb.SaveChangesAsync(ct).ConfigureAwait(false);

        try
        {
            var localTenant = await platDb.Tenants.AsNoTracking().FirstAsync(t => t.TenantId == job.TenantId, ct).ConfigureAwait(false);
            var tenantMeta = new TenantMetadata(
                envelope.TenantId,
                TenantSlug.Parse(localTenant.Slug, CultureInfo.InvariantCulture),
                localTenant.DisplayName,
                authState.Status,
                Enum.Parse<IsolationMode>(localTenant.IsolationMode),
                localTenant.Tier,
                authState.MetadataVersion,
                new TenantStorageDescriptor(Enum.Parse<IsolationMode>(localTenant.IsolationMode)),
                timeProvider.GetUtcNow());

            // Fresh DI scope + immutable ITenantContext (never relies on AsyncLocal!).
            using var workScope = scopeFactory.CreateScope();
            var tenantScopeFactory = workScope.ServiceProvider.GetRequiredService<ITenantScopeFactory>();
            var invDb = workScope.ServiceProvider.GetRequiredService<InventoryDbContext>();

            using (tenantScopeFactory.BeginScope(TenantContext.FromMetadata(tenantMeta, envelope.CorrelationId, false, timeProvider.GetUtcNow())))
            {
                await using var tx = await invDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

                // Crash-safe business idempotency via UNIQUE(TenantId, IdempotencyKey) on RestockOrders!
                var alreadyApplied = await invDb.RestockOrders.AsNoTracking()
                    .AnyAsync(r => r.IdempotencyKey == envelope.IdempotencyKey, ct)
                    .ConfigureAwait(false);

                if (!alreadyApplied)
                {
                    var product = await invDb.Products.FirstOrDefaultAsync(p => p.Sku == envelope.Payload.Sku, ct).ConfigureAwait(false);
                    if (product is null)
                    {
                        return await CompleteJobAsync(platDb, job, "FailedException", $"SKU '{envelope.Payload.Sku}' not found for tenant.", ct).ConfigureAwait(false);
                    }

                    product.Quantity += envelope.Payload.Delta;
                    invDb.StockMovements.Add(new StockMovement
                    {
                        Id = Guid.CreateVersion7(),
                        ProductId = product.Id,
                        Delta = envelope.Payload.Delta,
                        Reason = $"DurableJob:{envelope.IdempotencyKey}",
                        OccurredAtUtc = timeProvider.GetUtcNow()
                    });
                    invDb.RestockOrders.Add(new RestockOrder
                    {
                        Id = Guid.CreateVersion7(),
                        IdempotencyKey = envelope.IdempotencyKey,
                        Sku = envelope.Payload.Sku,
                        QuantityAdded = envelope.Payload.Delta,
                        ProcessedAtUtc = timeProvider.GetUtcNow()
                    });

                    await invDb.SaveChangesAsync(ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
            }

            return await CompleteJobAsync(platDb, job, "Executed", $"Restocked {envelope.Payload.Sku} by +{envelope.Payload.Delta}.", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Graceful shutdown: return interrupted job to Retried (do not lose it!).
            job.Status = "Retried";
            job.LastError = "Interrupted by graceful shutdown; will retry on restart.";
            await platDb.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            return await CompleteJobAsync(platDb, job, "FailedException", ex.Message, ct).ConfigureAwait(false);
        }
    }

    public async Task<FanOutReport> RunFanOutAsync(string actorId, CancellationToken ct)
    {
        List<LocalTenantRecord> tenants;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
            tenants = await db.Tenants.AsNoTracking().OrderBy(t => t.Slug).ToListAsync(ct).ConfigureAwait(false);
        }

        int executed = 0, skipRo = 0, skipSusp = 0, skipArch = 0, failedEx = 0, failedStale = 0, retried = 0;
        var details = new List<FanOutTenantOutcome>();

        foreach (var t in tenants)
        {
            var auth = await authoritativeVerifier.GetAuthoritativeStateAsync(TenantId.From(t.TenantId), ct).ConfigureAwait(false);
            if (!auth.Reachable)
            {
                retried++;
                details.Add(new(t.TenantId, t.Slug, "Retried", $"Authoritative check unreachable: {auth.Error}"));
                continue;
            }

            if (auth.MetadataVersion < t.MetadataVersion)
            {
                failedStale++;
                details.Add(new(t.TenantId, t.Slug, "FailedStaleMetadata", $"Authoritative v{auth.MetadataVersion} < local v{t.MetadataVersion}"));
                continue;
            }

            switch (auth.Status)
            {
                case TenantStatus.Active:
                    executed++;
                    details.Add(new(t.TenantId, t.Slug, "Executed", "Executed tenant inventory audit fan-out."));
                    break;
                case TenantStatus.ReadOnly:
                    skipRo++;
                    details.Add(new(t.TenantId, t.Slug, "SkippedReadOnly", "Skipped: ReadOnly tenant cannot run mutating fan-out jobs."));
                    break;
                case TenantStatus.Suspended:
                case TenantStatus.Offboarding:
                    skipSusp++;
                    details.Add(new(t.TenantId, t.Slug, "SkippedSuspended", $"Skipped: Tenant is {auth.Status}."));
                    break;
                case TenantStatus.Archived:
                    skipArch++;
                    details.Add(new(t.TenantId, t.Slug, "SkippedArchived", "Skipped: Tenant is Archived."));
                    break;
                default:
                    failedEx++;
                    details.Add(new(t.TenantId, t.Slug, "FailedException", $"Unexpected tenant status: {auth.Status}."));
                    break;
            }
        }

        using (var auditScope = scopeFactory.CreateScope())
        {
            var db = auditScope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
            db.AuditEntries.Add(new InventoryAuditRecord
            {
                Id = Guid.CreateVersion7(),
                TenantId = Guid.Empty,
                EventType = "inventory.jobs.fanout",
                ActorId = actorId,
                Outcome = "Completed",
                Detail = $"Executed={executed}, SkippedReadOnly={skipRo}, SkippedSuspended={skipSusp}, SkippedArchived={skipArch}, Failed={failedEx}, Stale={failedStale}, Retried={retried}",
                OccurredAtUtc = timeProvider.GetUtcNow()
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return new FanOutReport(executed, skipRo, skipSusp, skipArch, failedEx, failedStale, retried, details);
    }

    private async Task<DurableJobRecord> CompleteJobAsync(
        InventoryPlatformDbContext platDb,
        DurableJobRecord job,
        string status,
        string detail,
        CancellationToken ct)
    {
        job.Status = status;
        job.LastError = status == "Executed" ? null : detail;
        if (status is not ("Retried" or "Pending" or "Running"))
        {
            job.CompletedAtUtc = timeProvider.GetUtcNow();
        }

        platDb.AuditEntries.Add(new InventoryAuditRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = job.TenantId,
            EventType = $"inventory.job.{status.ToLowerInvariant()}",
            ActorId = job.ActorId,
            Outcome = status,
            Detail = detail,
            OccurredAtUtc = timeProvider.GetUtcNow()
        });

        await platDb.SaveChangesAsync(ct).ConfigureAwait(false);
        return job;
    }
}

public sealed class SqliteInventoryTenantStore(IServiceScopeFactory scopeFactory) : ITenantStore
{
    public async ValueTask<TenantMetadata?> FindByIdAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
        var r = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.TenantId == tenantId.Value, cancellationToken).ConfigureAwait(false);
        return r is null ? null : Map(r);
    }

    public async ValueTask<TenantMetadata?> FindBySlugAsync(TenantSlug slug, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
        var r = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Slug == slug.Value, cancellationToken).ConfigureAwait(false);
        return r is null ? null : Map(r);
    }

    public async ValueTask<IReadOnlyList<TenantId>> ListActiveIdsAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
        var ids = await db.Tenants.AsNoTracking()
            .Where(t => t.Status == nameof(TenantStatus.Active))
            .Select(t => t.TenantId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return ids.Select(TenantId.From).ToList();
    }

    private static TenantMetadata Map(LocalTenantRecord r)
    {
        var isolation = Enum.Parse<IsolationMode>(r.IsolationMode);
        return new TenantMetadata(
            TenantId.From(r.TenantId),
            TenantSlug.Parse(r.Slug, CultureInfo.InvariantCulture),
            r.DisplayName,
            Enum.Parse<TenantStatus>(r.Status),
            isolation,
            r.Tier,
            r.MetadataVersion,
            new TenantStorageDescriptor(isolation),
            r.UpdatedAtUtc);
    }
}

public sealed class InventoryPrincipalFactory(InventoryPlatformDbContext db) : ITenantPrincipalFactory
{
    public async ValueTask<TenantPrincipalContext> CreateAsync(HttpContext httpContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var endpoint = httpContext.GetEndpoint();
        var allowsHint = endpoint?.Metadata.GetMetadata<AllowHintTenantResolutionAttribute>() is not null;

        var user = httpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return new TenantPrincipalContext(false, null, false, new HashSet<TenantId>(), Array.Empty<string>(), allowsHint);
        }

        var subject = user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.Identity.Name;
        var roles = user.FindAll(ClaimTypes.Role).Concat(user.FindAll("role")).Select(c => c.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var memberships = new HashSet<TenantId>();
        if (!string.IsNullOrWhiteSpace(subject))
        {
            var ids = await db.Memberships.AsNoTracking()
                .Where(m => m.SubjectId == subject)
                .Select(m => m.TenantId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var id in ids) memberships.Add(TenantId.From(id));
        }

        return new TenantPrincipalContext(true, subject, IsPlatformAdmin: false, memberships, roles, allowsHint);
    }
}

public sealed class DurableJobBackgroundWorker(DurableJobProcessor processor) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await processor.RecoverInterruptedJobsAsync(stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
                await processor.ProcessPendingJobsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
