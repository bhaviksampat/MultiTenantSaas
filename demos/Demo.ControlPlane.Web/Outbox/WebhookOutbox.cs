using System.Security.Cryptography;
using System.Text;
using Demo.ControlPlane.Web.Data;
using Demo.ControlPlane.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Demo.ControlPlane.Web.Outbox;

/// <summary>
/// Signs and verifies service-to-service webhooks using HMAC-SHA256 over the exact
/// HTTP method, request path, timestamp, nonce, and exact body bytes with constant-time comparison.
/// </summary>
public static class HmacWebhookSigner
{
    public const string TimestampHeader = "X-MT-Timestamp";
    public const string NonceHeader = "X-MT-Nonce";
    public const string SignatureHeader = "X-MT-Signature";

    public static string ComputeSignature(
        byte[] signingKey,
        string httpMethod,
        string requestPath,
        string timestamp,
        string nonce,
        ReadOnlySpan<byte> bodyBytes)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(httpMethod);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(timestamp);
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);

        var bodyHashHex = Convert.ToHexStringLower(SHA256.HashData(bodyBytes));
        var canonical = $"{httpMethod.ToUpperInvariant()}\n{requestPath}\n{timestamp}\n{nonce}\n{bodyHashHex}";
        var mac = HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(mac);
    }

    public static bool VerifySignature(
        byte[] signingKey,
        string httpMethod,
        string requestPath,
        string timestamp,
        string nonce,
        ReadOnlySpan<byte> bodyBytes,
        string providedSignature,
        TimeSpan maxClockSkew,
        DateTimeOffset utcNow,
        out string? failureReason)
    {
        failureReason = null;

        if (!DateTimeOffset.TryParse(timestamp, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsedTs))
        {
            failureReason = "Invalid webhook timestamp format.";
            return false;
        }

        if ((utcNow - parsedTs).Duration() > maxClockSkew)
        {
            failureReason = "Webhook timestamp outside allowed clock skew window.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(nonce) || string.IsNullOrWhiteSpace(providedSignature))
        {
            failureReason = "Missing webhook nonce or signature.";
            return false;
        }

        var expectedHex = ComputeSignature(signingKey, httpMethod, requestPath, timestamp, nonce, bodyBytes);
        var expectedBytes = Encoding.ASCII.GetBytes(expectedHex);
        var providedBytes = Encoding.ASCII.GetBytes(providedSignature.Trim().ToLowerInvariant());

        if (expectedBytes.Length != providedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
        {
            failureReason = "Webhook HMAC signature mismatch.";
            return false;
        }

        return true;
    }

    public static async Task<(bool Accepted, string? Error)> VerifyWithReplayProtectionAsync(
        ControlPlaneDbContext db,
        byte[] signingKey,
        string httpMethod,
        string requestPath,
        string timestamp,
        string nonce,
        byte[] bodyBytes,
        string providedSignature,
        TimeSpan maxClockSkew,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        if (!VerifySignature(signingKey, httpMethod, requestPath, timestamp, nonce, bodyBytes, providedSignature, maxClockSkew, utcNow, out var reason))
        {
            return (false, reason);
        }

        var exists = await db.UsedNonces.AsNoTracking().AnyAsync(n => n.Nonce == nonce, cancellationToken).ConfigureAwait(false);
        if (exists)
        {
            return (false, "Webhook nonce replay detected.");
        }

        db.UsedNonces.Add(new UsedNonceRecord
        {
            Nonce = nonce,
            ExpiresAtUtc = utcNow.Add(maxClockSkew * 2)
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return (true, null);
        }
        catch (DbUpdateException)
        {
            return (false, "Webhook nonce replay detected.");
        }
    }
}

/// <summary>
/// Processes pending invalidation outbox messages with retry/exponential backoff and dead-letter handling.
/// Note: Successful webhook delivery is NEVER treated as the authorization boundary.
/// </summary>
public sealed class OutboxDispatcherProcessor(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    ControlPlaneRuntimeState runtimeState,
    TimeProvider timeProvider) : IDisposable
{
    private readonly SemaphoreSlim _dispatchLock = new(1, 1);

    public void Dispose() => _dispatchLock.Dispose();

    public async Task<int> ProcessDueAsync(CancellationToken cancellationToken = default)
    {
        await _dispatchLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ProcessDueCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dispatchLock.Release();
        }
    }

    private async Task<int> ProcessDueCoreAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var auditService = scope.ServiceProvider.GetRequiredService<Services.ControlPlaneService>();
        var now = timeProvider.GetUtcNow();

        // SQLite cannot translate DateTimeOffset ordering/comparisons in WHERE; filter Status in SQL, then due time in memory.
        var candidates = await db.OutboxMessages
            .Where(m => m.Status == "Pending" || m.Status == "Retrying")
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var due = candidates
            .Where(m => m.NextAttemptAtUtc <= now)
            .OrderBy(m => m.CreatedAtUtc)
            .Take(20)
            .ToList();

        var processed = 0;
        var client = httpClientFactory.CreateClient("webhook-dispatcher");

        foreach (var msg in due)
        {
            processed++;
            msg.AttemptCount++;

            if (runtimeState.DisableWebhookDelivery)
            {
                await MarkFailureAsync(db, auditService, msg, "Webhook delivery deliberately disabled (simulated outage).", now, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            try
            {
                var uri = new Uri(msg.TargetUrl);
                var bodyBytes = Encoding.UTF8.GetBytes(msg.PayloadJson);
                var timestamp = now.ToUniversalTime().ToString("O");
                var signature = HmacWebhookSigner.ComputeSignature(
                    runtimeState.WebhookSigningKey,
                    HttpMethod.Post.Method,
                    uri.AbsolutePath,
                    timestamp,
                    msg.Nonce,
                    bodyBytes);

                using var req = new HttpRequestMessage(HttpMethod.Post, uri)
                {
                    Content = new ByteArrayContent(bodyBytes)
                };
                req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                req.Headers.Add(HmacWebhookSigner.TimestampHeader, timestamp);
                req.Headers.Add(HmacWebhookSigner.NonceHeader, msg.Nonce);
                req.Headers.Add(HmacWebhookSigner.SignatureHeader, signature);

                using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    msg.Status = "Delivered";
                    msg.DeliveredAtUtc = now;
                    msg.LastError = null;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await MarkFailureAsync(db, auditService, msg, $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}", now, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
            {
                await MarkFailureAsync(db, auditService, msg, ex.Message, now, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return processed;
    }

    private static async Task MarkFailureAsync(
        ControlPlaneDbContext db,
        Services.ControlPlaneService auditService,
        OutboxMessageRecord msg,
        string error,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        msg.LastError = error;
        if (msg.AttemptCount >= msg.MaxAttempts)
        {
            msg.Status = "DeadLetter";
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await auditService.TryAppendSystemAuditAsync(
                "controlplane.webhook.dead_letter",
                msg.TenantId,
                msg.Id.ToString("N"),
                "Failed",
                $"Outbox message {msg.Id} dead-lettered after {msg.AttemptCount} attempts: {error}",
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            msg.Status = "Retrying";
            msg.NextAttemptAtUtc = now.AddSeconds(Math.Pow(2, msg.AttemptCount) * 2);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

public sealed class OutboxBackgroundWorker(
    OutboxDispatcherProcessor processor,
    ILogger<OutboxBackgroundWorker> logger) : BackgroundService
{
    private static readonly Action<ILogger, Exception?> LogOutboxError =
        LoggerMessage.Define(LogLevel.Warning, new EventId(3001, nameof(LogOutboxError)), "Outbox dispatcher loop encountered an error.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await processor.ProcessDueAsync(stoppingToken).ConfigureAwait(false);
                await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogOutboxError(logger, ex);
            }
        }
    }
}
