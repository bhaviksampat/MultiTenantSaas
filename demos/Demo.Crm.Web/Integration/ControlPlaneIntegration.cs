using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demo.Crm.Web.Data;
using Microsoft.EntityFrameworkCore;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.AspNetCore.Authorization;
using MultiTenantSaas.AspNetCore.Endpoints;
using MultiTenantSaas.Caching;

namespace Demo.Crm.Web.Integration;

public sealed class CrmRuntimeState
{
    public const string JwtIssuer = "https://pulsecrm.demo.local";
    public const string JwtAudience = "pulsecrm-data-plane-api";

    public byte[] JwtSigningKey { get; } = RandomNumberGenerator.GetBytes(32);
    public byte[] WebhookSigningKey { get; }
    public bool StrictAuthoritativeStateCheck { get; set; }
    public string? ControlPlaneBaseUrl { get; set; }

    public CrmRuntimeState(string? webhookSecret, bool strictMode, string? controlPlaneBaseUrl)
    {
        WebhookSigningKey = string.IsNullOrWhiteSpace(webhookSecret)
            ? RandomNumberGenerator.GetBytes(32)
            : Encoding.UTF8.GetBytes(webhookSecret);
        StrictAuthoritativeStateCheck = strictMode;
        ControlPlaneBaseUrl = controlPlaneBaseUrl;
    }
}

public static class CrmHmacHelper
{
    public const string TimestampHeader = "X-MT-Timestamp";
    public const string NonceHeader = "X-MT-Nonce";
    public const string SignatureHeader = "X-MT-Signature";

    public static string ComputeSignature(
        byte[] key,
        string method,
        string path,
        string timestamp,
        string nonce,
        ReadOnlySpan<byte> bodyBytes)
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
            reason = "Invalid timestamp header.";
            return false;
        }

        if ((utcNow - ts).Duration() > maxClockSkew)
        {
            reason = "Timestamp outside allowed clock skew window.";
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
            reason = "Invalid HMAC signature.";
            return false;
        }

        return true;
    }
}

public sealed record AuthoritativeCheckResult(bool Allowed, int StatusCode, string Code, string Detail);

/// <summary>
/// Queries the isolated Control Plane service using HMAC-SHA256 service auth to verify
/// authoritative tenant lifecycle state before allowing mutating writes.
/// In strict mode, unreachable Control Plane or stale/suspended status FAILS CLOSED.
/// </summary>
public sealed class AuthoritativeStateVerifier(
    IHttpClientFactory httpClientFactory,
    IServiceScopeFactory scopeFactory,
    ITenantMetadataCache metadataCache,
    ITenantCache tenantCache,
    CrmRuntimeState runtimeState,
    TimeProvider timeProvider)
{
    public async Task<AuthoritativeCheckResult> VerifyWriteAllowedAsync(
        TenantId tenantId,
        long cachedVersion,
        CancellationToken cancellationToken = default)
    {
        if (!runtimeState.StrictAuthoritativeStateCheck || string.IsNullOrWhiteSpace(runtimeState.ControlPlaneBaseUrl))
        {
            return new AuthoritativeCheckResult(true, 200, "ok", "Non-strict standalone mode.");
        }

        try
        {
            var baseUrl = runtimeState.ControlPlaneBaseUrl.TrimEnd('/');
            var path = $"/internal/tenants/{tenantId.Value:D}/state";
            var uri = new Uri($"{baseUrl}{path}");
            var ts = timeProvider.GetUtcNow().ToUniversalTime().ToString("O");
            var nonce = Guid.NewGuid().ToString("N");
            var sig = CrmHmacHelper.ComputeSignature(runtimeState.WebhookSigningKey, "GET", path, ts, nonce, []);

            var client = httpClientFactory.CreateClient("controlplane-state");
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Add(CrmHmacHelper.TimestampHeader, ts);
            req.Headers.Add(CrmHmacHelper.NonceHeader, nonce);
            req.Headers.Add(CrmHmacHelper.SignatureHeader, sig);

            using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new AuthoritativeCheckResult(
                    false,
                    StatusCodes.Status503ServiceUnavailable,
                    "tenant.authoritative_state_unavailable",
                    $"Control Plane returned HTTP {(int)resp.StatusCode}; strict mode fails closed.");
            }

            using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var doc = await JsonSerializer.DeserializeAsync<JsonElement>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            var statusStr = doc.GetProperty("status").GetString() ?? string.Empty;
            var version = doc.GetProperty("metadataVersion").GetInt64();
            if (!Enum.TryParse<TenantStatus>(statusStr, ignoreCase: true, out var liveStatus))
            {
                return new AuthoritativeCheckResult(
                    false,
                    StatusCodes.Status503ServiceUnavailable,
                    "tenant.authoritative_state_invalid",
                    "Control Plane returned an unrecognized tenant status; failing closed.");
            }

            // Sync local cache immediately if authoritative version moved ahead.
            if (version > cachedVersion)
            {
                await SyncLocalTenantAsync(tenantId, liveStatus, version, cancellationToken).ConfigureAwait(false);
            }

            if (!TenantLifecyclePolicy.AllowsWrites(liveStatus))
            {
                var statusCode = liveStatus is TenantStatus.Suspended or TenantStatus.Offboarding
                    ? StatusCodes.Status423Locked
                    : StatusCodes.Status403Forbidden;
                return new AuthoritativeCheckResult(
                    false,
                    statusCode,
                    "tenant.authoritative_write_blocked",
                    $"Authoritative Control Plane state is '{liveStatus}' (v{version}); write rejected despite stale local cache (v{cachedVersion}).");
            }

            return new AuthoritativeCheckResult(true, 200, "ok", "Authoritative state verified.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException)
        {
            return new AuthoritativeCheckResult(
                false,
                StatusCodes.Status503ServiceUnavailable,
                "tenant.authoritative_state_unavailable",
                $"Control Plane unreachable ({ex.Message}); strict mode fails closed.");
        }
    }

    private async Task SyncLocalTenantAsync(TenantId tenantId, TenantStatus liveStatus, long liveVersion, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var dirDb = scope.ServiceProvider.GetRequiredService<CrmDirectoryDbContext>();
        var local = await dirDb.Tenants.FirstOrDefaultAsync(t => t.TenantId == tenantId.Value, ct).ConfigureAwait(false);
        if (local is not null && liveVersion > local.MetadataVersion)
        {
            local.Status = liveStatus.ToString();
            local.MetadataVersion = liveVersion;
            local.UpdatedAtUtc = timeProvider.GetUtcNow();
            await dirDb.SaveChangesAsync(ct).ConfigureAwait(false);
            metadataCache.Invalidate(tenantId, TenantSlug.Parse(local.Slug, CultureInfo.InvariantCulture));
            tenantCache.InvalidateTenant(tenantId);
        }
    }
}

public sealed class SqliteCrmTenantStore(IServiceScopeFactory scopeFactory) : ITenantStore
{
    public async ValueTask<TenantMetadata?> FindByIdAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CrmDirectoryDbContext>();
        var r = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.TenantId == tenantId.Value, cancellationToken).ConfigureAwait(false);
        return r is null ? null : Map(r);
    }

    public async ValueTask<TenantMetadata?> FindBySlugAsync(TenantSlug slug, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CrmDirectoryDbContext>();
        var r = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Slug == slug.Value, cancellationToken).ConfigureAwait(false);
        return r is null ? null : Map(r);
    }

    public async ValueTask<IReadOnlyList<TenantId>> ListActiveIdsAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CrmDirectoryDbContext>();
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

/// <summary>
/// Authoritative DB-backed principal factory: NEVER trusts forged JWT membership claims and
/// NEVER grants implicit Data Plane access to platform-admin without explicit membership/bypass.
/// </summary>
public sealed class CrmPrincipalFactory(CrmDirectoryDbContext directoryDb) : ITenantPrincipalFactory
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

        var subject = user.FindFirstValue("sub")
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.Identity.Name;

        var roles = user.FindAll(ClaimTypes.Role)
            .Concat(user.FindAll("role"))
            .Select(c => c.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Load AUTHORITATIVE tenant memberships from crm.db — forged JWT claims are IGNORED!
        var memberships = new HashSet<TenantId>();
        if (!string.IsNullOrWhiteSpace(subject))
        {
            var rows = await directoryDb.Memberships.AsNoTracking()
                .Where(m => m.SubjectId == subject)
                .Select(m => m.TenantId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var id in rows)
            {
                memberships.Add(TenantId.From(id));
            }
        }

        // Strict policy: platform-admin does NOT get implicit Data Plane bypass without an explicit grant!
        return new TenantPrincipalContext(
            IsAuthenticated: true,
            SubjectId: subject,
            IsPlatformAdmin: false,
            AuthorizedTenants: memberships,
            Roles: roles,
            EndpointAllowsHintResolution: allowsHint);
    }
}
