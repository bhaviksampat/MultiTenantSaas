using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Demo.Crm.Web;
using Demo.Crm.Web.Data;
using Demo.Crm.Web.Domain;
using Demo.Crm.Web.Integration;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.AspNetCore;
using MultiTenantSaas.AspNetCore.Endpoints;
using MultiTenantSaas.AspNetCore.ProblemDetails;
using MultiTenantSaas.Caching;
using MultiTenantSaas.Core.Context;
using MultiTenantSaas.EntityFrameworkCore;
using MultiTenantSaas.Observability;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var strict = !string.Equals(cfg["Crm:StrictAuthoritativeStateCheck"], "false", StringComparison.OrdinalIgnoreCase);
    return new CrmRuntimeState(
        cfg["Crm:WebhookSecret"],
        strict,
        cfg["Crm:ControlPlaneBaseUrl"]);
});

builder.Services.AddSingleton<MultiTenantTelemetry>();
builder.Services.AddSingleton<TelemetryCapture>();
builder.Services.AddHttpClient("controlplane-state", c => c.Timeout = TimeSpan.FromSeconds(3));

builder.Services.AddDbContext<CrmDirectoryDbContext>((sp, opts) =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var path = cfg["Crm:DirectoryDatabasePath"] ?? Path.Combine(env.ContentRootPath, "crm-directory.db");
    opts.UseSqlite($"Data Source={path}");
});

builder.Services.AddDbContext<CrmDbContext>((sp, opts) =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var path = cfg["Crm:DatabasePath"] ?? Path.Combine(env.ContentRootPath, "crm.db");
    opts.UseSqlite($"Data Source={path}").UseMultiTenantSaas(sp);
});

builder.Services.AddSingleton<ITenantStore, SqliteCrmTenantStore>();
builder.Services.AddSingleton<AuthoritativeStateVerifier>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<CrmRuntimeState>((options, state) =>
    {
        // Preserve standard JWT claim names ("tid", "sub", "role") instead of remapping "tid" to WS-Fed tenantid URI.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = CrmRuntimeState.JwtIssuer,
            ValidateAudience = true,
            ValidAudience = CrmRuntimeState.JwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(state.JwtSigningKey),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };
    });
builder.Services.AddAuthorization();

var enterpriseLimit = builder.Configuration.GetValue("Crm:EnterpriseRateLimit", 120);
var proLimit = builder.Configuration.GetValue("Crm:ProRateLimit", 120);
var maxCacheEntries = builder.Configuration.GetValue("Crm:MaxCacheEntriesPerTenant", 25);
var maxCacheBytes = builder.Configuration.GetValue("Crm:MaxCacheBytesPerTenant", 64L * 1024L);

builder.Services
    .AddMultiTenantSaas()
    .WithPrincipalFactory<CrmPrincipalFactory>()
    .WithResolution(r => r
        .FromJwtClaim("tid")
        .FromHeader("X-Tenant-Id")
        .FromSubdomain("crm.demo.local"))
    .WithTenantRateLimiting(rl =>
    {
        rl.TierPermitLimits["enterprise"] = enterpriseLimit;
        rl.TierPermitLimits["pro"] = proLimit;
        rl.TierPermitLimits["starter"] = 60;
        rl.PerUserPermitLimit = 1000;
        rl.PerEndpointPermitLimit = 1000;
    });

builder.Services.AddMultiTenantEfCore();
builder.Services.AddMultiTenantCaching(opts =>
{
    opts.DefaultMaxEntriesPerTenant = maxCacheEntries;
    opts.DefaultMaxBytesPerTenant = maxCacheBytes;
});

var app = builder.Build();

// Initialize databases, deterministic demo seed data, and late-bound config overrides (e.g., WebApplicationFactory).
using (var scope = app.Services.CreateScope())
{
    var rlOpts = scope.ServiceProvider.GetRequiredService<MultiTenantSaas.AspNetCore.RateLimiting.TenantRateLimitingOptions>();
    rlOpts.TierPermitLimits["enterprise"] = app.Configuration.GetValue("Crm:EnterpriseRateLimit", rlOpts.TierPermitLimits["enterprise"]);
    rlOpts.TierPermitLimits["pro"] = app.Configuration.GetValue("Crm:ProRateLimit", rlOpts.TierPermitLimits["pro"]);

    var dirDb = scope.ServiceProvider.GetRequiredService<CrmDirectoryDbContext>();
    var crmDb = scope.ServiceProvider.GetRequiredService<CrmDbContext>();
    await dirDb.Database.EnsureCreatedAsync().ConfigureAwait(false);
    await crmDb.Database.EnsureCreatedAsync().ConfigureAwait(false);
    await CrmSeeder.SeedIfEmptyAsync(app.Services).ConfigureAwait(false);
    _ = scope.ServiceProvider.GetRequiredService<TelemetryCapture>();
}

// Strict CSP & security headers.
app.Use(async (context, next) =>
{
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next().ConfigureAwait(false);
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();   // Step 1: Authenticate first

// Reject invalid/expired Bearer tokens immediately with 401 before tenant resolution (never fall through as anonymous).
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) &&
        context.Request.Headers.Authorization.Any(h => h?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) &&
        context.User.Identity?.IsAuthenticated != true)
    {
        await TenantProblemDetailsWriter.WriteAsync(
            context,
            StatusCodes.Status401Unauthorized,
            "auth.invalid_or_expired_token",
            "Unauthorized",
            "The provided Bearer token is invalid or expired.",
            context.TraceIdentifier,
            context.RequestAborted).ConfigureAwait(false);
        return;
    }

    await next().ConfigureAwait(false);
});

app.UseMultiTenantSaas();  // Steps 2-8: Package-enforced isolation
app.UseRateLimiter();

// Authoritative Control Plane state verification filter for mutating /api/* writes!
app.Use(async (context, next) =>
{
    var isApiWrite = context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) &&
        (HttpMethods.IsPost(context.Request.Method) ||
         HttpMethods.IsPut(context.Request.Method) ||
         HttpMethods.IsPatch(context.Request.Method) ||
         HttpMethods.IsDelete(context.Request.Method));

    if (isApiWrite)
    {
        var tenant = context.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
        if (tenant is not null && !tenant.IsBypassActive)
        {
            var verifier = context.RequestServices.GetRequiredService<AuthoritativeStateVerifier>();
            var check = await verifier.VerifyWriteAllowedAsync(tenant.TenantId, tenant.MetadataVersion, context.RequestAborted)
                .ConfigureAwait(false);
            if (!check.Allowed)
            {
                await TenantProblemDetailsWriter.WriteAsync(
                    context,
                    check.StatusCode,
                    check.Code,
                    "Authoritative Tenant State Check Failed",
                    check.Detail,
                    tenant.CorrelationId,
                    context.RequestAborted).ConfigureAwait(false);
                return;
            }
        }
    }

    await next().ConfigureAwait(false);
});

app.MapGet("/health", () => Results.Ok(new { service = "Demo.Crm.Web", status = "ok", version = "1.0.2-demo.1" }))
    .AsGlobalEndpoint();

app.MapGet("/demo/tenants", async (CrmDirectoryDbContext dirDb, CancellationToken ct) =>
    Results.Ok(await dirDb.Tenants.AsNoTracking().OrderBy(t => t.Slug).ToListAsync(ct).ConfigureAwait(false)))
    .AsGlobalEndpoint();

// Development-only HS256 JWT token issuer (CSPRNG key, never exposed).
app.MapPost("/demo/auth/token", async (DemoCrmTokenRequest req, CrmDirectoryDbContext dirDb, CrmRuntimeState state, TimeProvider time, CancellationToken ct) =>
{
    if (!app.Environment.IsDevelopment())
    {
        return Results.NotFound();
    }

    var tenants = await dirDb.Tenants.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
    TenantId FindId(string slug) => TenantId.From(tenants.First(t => t.Slug == slug).TenantId);

    var now = time.GetUtcNow();
    var (subject, tid, memberships, role, expired) = req.Persona switch
    {
        "bob@northstar" => ("bob@northstar-io.local", FindId("northstar-io"), new[] { FindId("northstar-io") }, "member", false),
        "alice2@acme" => ("alice2@acme-corp.local", FindId("acme-corp"), new[] { FindId("acme-corp") }, "member", false),
        "maya@acme" => ("maya@multi.local", FindId("acme-corp"), new[] { FindId("acme-corp"), FindId("northstar-io") }, "member", false),
        "maya@northstar" => ("maya@multi.local", FindId("northstar-io"), new[] { FindId("acme-corp"), FindId("northstar-io") }, "member", false),
        "ops@platform" => ("ops@platform.local", FindId("acme-corp"), Array.Empty<TenantId>(), "platform-admin", false),
        "zenith@readonly" => ("viewer@zenith-labs.local", FindId("zenith-labs"), new[] { FindId("zenith-labs") }, "member", false),
        "paused@suspended" => ("user@paused-co.local", FindId("paused-co"), new[] { FindId("paused-co") }, "member", false),
        "archived@co" => ("user@archived-co.local", FindId("archived-co"), new[] { FindId("archived-co") }, "member", false),
        "forged@northstar" => ("alice@acme-corp.local", FindId("northstar-io"), new[] { FindId("northstar-io") }, "member", false),
        "expired@acme" => ("alice@acme-corp.local", FindId("acme-corp"), new[] { FindId("acme-corp") }, "member", true),
        _ => ("alice@acme-corp.local", FindId("acme-corp"), new[] { FindId("acme-corp") }, "member", false)
    };

    var claims = new List<Claim>
    {
        new(JwtRegisteredClaimNames.Sub, subject),
        new("tid", tid.ToString()),
        new(ClaimTypes.Role, role),
        new("role", role),
        new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
    };

    foreach (var m in memberships)
    {
        claims.Add(new Claim("tenant_memberships", m.ToString()));
    }

    var issuedAt = expired ? now.AddMinutes(-20) : now;
    var expiresAt = expired ? now.AddMinutes(-5) : now.AddMinutes(30);

    var jwt = new JwtSecurityToken(
        issuer: CrmRuntimeState.JwtIssuer,
        audience: CrmRuntimeState.JwtAudience,
        claims: claims,
        notBefore: issuedAt.UtcDateTime,
        expires: expiresAt.UtcDateTime,
        signingCredentials: new SigningCredentials(new SymmetricSecurityKey(state.JwtSigningKey), SecurityAlgorithms.HmacSha256));

    var token = new JwtSecurityTokenHandler().WriteToken(jwt);
    return Results.Ok(new
    {
        token,
        subject,
        tid = tid.ToString(),
        role,
        memberships = memberships.Select(m => m.ToString()).ToArray(),
        expiresAtUtc = expiresAt,
        warning = "DEV DEMO ONLY — authoritative memberships are still verified against crm.db."
    });
}).AsGlobalEndpoint();

// HMAC-authenticated invalidation webhook receiver with durable replay protection.
app.MapPost("/internal/tenant-events/invalidate", async (
    HttpContext httpContext,
    CrmDirectoryDbContext dirDb,
    ITenantMetadataCache metadataCache,
    ITenantCache tenantCache,
    CrmRuntimeState state,
    TimeProvider time,
    CancellationToken ct) =>
{
    using var ms = new MemoryStream();
    await httpContext.Request.Body.CopyToAsync(ms, ct).ConfigureAwait(false);
    var bodyBytes = ms.ToArray();

    var ts = httpContext.Request.Headers[CrmHmacHelper.TimestampHeader].ToString();
    var nonce = httpContext.Request.Headers[CrmHmacHelper.NonceHeader].ToString();
    var sig = httpContext.Request.Headers[CrmHmacHelper.SignatureHeader].ToString();

    if (!CrmHmacHelper.VerifySignature(
        state.WebhookSigningKey,
        httpContext.Request.Method,
        httpContext.Request.Path.Value ?? "/",
        ts,
        nonce,
        bodyBytes,
        sig,
        TimeSpan.FromSeconds(60),
        time.GetUtcNow(),
        out var err))
    {
        return Results.Problem(title: "Webhook Signature Invalid", detail: err, statusCode: StatusCodes.Status401Unauthorized);
    }

    if (await dirDb.UsedNonces.AsNoTracking().AnyAsync(n => n.Nonce == nonce, ct).ConfigureAwait(false))
    {
        return Results.Problem(title: "Webhook Replay Rejected", detail: "Nonce already processed.", statusCode: StatusCodes.Status401Unauthorized);
    }

    dirDb.UsedNonces.Add(new UsedWebhookNonce { Nonce = nonce, ExpiresAtUtc = time.GetUtcNow().AddMinutes(5) });

    var evt = JsonSerializer.Deserialize<JsonElement>(bodyBytes);
    var tenantIdGuid = evt.GetProperty("tenantId").GetGuid();
    var status = evt.GetProperty("status").GetString() ?? "Suspended";
    var version = evt.GetProperty("metadataVersion").GetInt64();

    var local = await dirDb.Tenants.FirstOrDefaultAsync(t => t.TenantId == tenantIdGuid, ct).ConfigureAwait(false);
    if (local is not null && version >= local.MetadataVersion)
    {
        local.Status = status;
        local.MetadataVersion = version;
        local.UpdatedAtUtc = time.GetUtcNow();
        metadataCache.Invalidate(TenantId.From(tenantIdGuid), TenantSlug.Parse(local.Slug, CultureInfo.InvariantCulture));
        tenantCache.InvalidateTenant(TenantId.From(tenantIdGuid));
    }

    await dirDb.SaveChangesAsync(ct).ConfigureAwait(false);
    return Results.Ok(new { invalidated = true, tenantId = tenantIdGuid, status, version });
}).AsGlobalEndpoint();

// Ordinary CRM Domain Endpoints — ZERO manual Where(x => x.TenantId == ...) anywhere!
app.MapGet("/api/dashboard", async (CrmDbContext db, ITenantContextAccessor ctx, ITenantCache cache, CancellationToken ct) =>
{
    var tenant = ctx.Required;
    var accounts = await cache.GetOrCreateAsync(
        "accounts:summary",
        async token => await db.Accounts.AsNoTracking().ToListAsync(token).ConfigureAwait(false),
        cancellationToken: ct).ConfigureAwait(false);
    var deals = await db.Deals.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

    return Results.Ok(new
    {
        tenant = tenant.TenantSlug.Value,
        tenantId = tenant.TenantId.ToString(),
        status = tenant.Status.ToString(),
        tier = tenant.Tier,
        isolationMode = tenant.IsolationMode.ToString(),
        metadataVersion = tenant.MetadataVersion,
        accountCount = accounts.Count,
        dealCount = deals.Count,
        pipelineValue = deals.Sum(d => d.Amount),
        cacheUsage = cache.GetUsage(tenant.TenantId)
    });
});

app.MapGet("/api/accounts", async (bool? includeDeleted, CrmDbContext db, CancellationToken ct) =>
{
    var query = includeDeleted == true
        ? db.Accounts.IgnoreQueryFilters([TenantQueryFilterNames.SoftDeleteFilter]).AsNoTracking()
        : db.Accounts.AsNoTracking();
    return Results.Ok(await query.OrderBy(a => a.Name).ToListAsync(ct).ConfigureAwait(false));
});

app.MapPost("/api/accounts", async (CreateAccountDto dto, CrmDbContext db, ITenantCache cache, ITenantContextAccessor ctx, TimeProvider time, CancellationToken ct) =>
{
    var account = new Account
    {
        Id = Guid.CreateVersion7(),
        Name = dto.Name.Trim(),
        Industry = dto.Industry.Trim(),
        AnnualRevenue = dto.AnnualRevenue,
        CreatedAtUtc = time.GetUtcNow()
    };
    db.Accounts.Add(account);
    await db.SaveChangesAsync(ct).ConfigureAwait(false);
    cache.Remove("accounts:summary");
    return Results.Created($"/api/accounts/{account.Id}", account);
});

app.MapPut("/api/accounts/{id:guid}", async (Guid id, UpdateAccountDto dto, CrmDbContext db, ITenantCache cache, CancellationToken ct) =>
{
    var account = await db.Accounts.IgnoreQueryFilters([TenantQueryFilterNames.SoftDeleteFilter])
        .FirstOrDefaultAsync(a => a.Id == id, ct).ConfigureAwait(false);
    if (account is null)
    {
        return Results.NotFound();
    }

    account.Name = dto.Name.Trim();
    account.Industry = dto.Industry.Trim();
    account.AnnualRevenue = dto.AnnualRevenue;
    await db.SaveChangesAsync(ct).ConfigureAwait(false);
    cache.Remove("accounts:summary");
    return Results.Ok(account);
});

app.MapDelete("/api/accounts/{id:guid}", async (Guid id, CrmDbContext db, ITenantCache cache, CancellationToken ct) =>
{
    var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == id, ct).ConfigureAwait(false);
    if (account is null)
    {
        return Results.NotFound();
    }

    account.IsDeleted = true;
    await db.SaveChangesAsync(ct).ConfigureAwait(false);
    cache.Remove("accounts:summary");
    return Results.Ok(new { softDeleted = true, id });
});

app.MapPost("/api/accounts/{id:guid}/restore", async (Guid id, CrmDbContext db, ITenantCache cache, CancellationToken ct) =>
{
    var account = await db.Accounts.IgnoreQueryFilters([TenantQueryFilterNames.SoftDeleteFilter])
        .FirstOrDefaultAsync(a => a.Id == id, ct).ConfigureAwait(false);
    if (account is null)
    {
        return Results.NotFound();
    }

    account.IsDeleted = false;
    await db.SaveChangesAsync(ct).ConfigureAwait(false);
    cache.Remove("accounts:summary");
    return Results.Ok(account);
});

app.MapPost("/api/accounts/bulk-archive", async (CrmDbContext db, ITenantContextAccessor accessor, ITenantCache cache, CancellationToken ct) =>
{
    var affected = await db.Accounts
        .Where(a => a.Status == "Active")
        .ExecuteUpdateForTenantAsync(accessor, s => s.SetProperty(a => a.Status, "Archived"), ct)
        .ConfigureAwait(false);
    cache.Remove("accounts:summary");
    return Results.Ok(new { affectedRows = affected });
});

app.MapGet("/api/deals", async (CrmDbContext db, CancellationToken ct) =>
    Results.Ok(await db.Deals.AsNoTracking().OrderBy(d => d.Title).ToListAsync(ct).ConfigureAwait(false)));

app.MapPost("/api/deals", async (CreateDealDto dto, CrmDbContext db, TimeProvider time, CancellationToken ct) =>
{
    var deal = new Deal
    {
        Id = Guid.CreateVersion7(),
        AccountId = dto.AccountId,
        Title = dto.Title.Trim(),
        Amount = dto.Amount,
        Stage = dto.Stage.Trim(),
        CreatedAtUtc = time.GetUtcNow()
    };
    db.Deals.Add(deal);
    await db.SaveChangesAsync(ct).ConfigureAwait(false);
    return Results.Created($"/api/deals/{deal.Id}", deal);
});

app.MapGet("/api/cache/status", (ITenantCache cache, ITenantContextAccessor ctx) =>
{
    var tenant = ctx.Required;
    return Results.Ok(new
    {
        tenantId = tenant.TenantId.ToString(),
        keyPrefix = $"t:{tenant.TenantId}:v{tenant.MetadataVersion}:",
        usage = cache.GetUsage(tenant.TenantId)
    });
});

app.MapPost("/api/cache/invalidate", (ITenantCache cache, ITenantContextAccessor ctx) =>
{
    cache.InvalidateTenant(ctx.Required.TenantId);
    return Results.Ok(new { invalidated = true, usage = cache.GetUsage(ctx.Required.TenantId) });
});

app.MapPost("/api/cache/flood", async (ITenantCache cache, ITenantContextAccessor ctx, CancellationToken ct) =>
{
    var stored = 0;
    try
    {
        for (var i = 0; i < 100; i++)
        {
            await cache.StoreAsync($"flood-{i}", new string('X', 2048), cancellationToken: ct).ConfigureAwait(false);
            stored++;
        }

        return Results.Ok(new { stored, quotaHit = false });
    }
    catch (TenantCacheQuotaExceededException ex)
    {
        return Results.Problem(
            title: "Cache Quota Exceeded",
            detail: $"{ex.Message} (stored {stored} entries before rejection)",
            statusCode: StatusCodes.Status429TooManyRequests);
    }
});

app.MapGet("/api/telemetry", (TelemetryCapture capture) =>
    Results.Ok(new
    {
        observedMetricTagKeys = capture.GetMetricTagKeys(),
        metricContainsTenantId = capture.GetMetricTagKeys().Any(k => k.Contains("tenant.id", StringComparison.OrdinalIgnoreCase)),
        recentTraceTags = capture.GetRecentTraceTags()
    }));

app.Run();

public partial class Program;

namespace Demo.Crm.Web
{
    public sealed record DemoCrmTokenRequest(string Persona);
    public sealed record CreateAccountDto(string Name, string Industry, decimal AnnualRevenue);
    public sealed record UpdateAccountDto(string Name, string Industry, decimal AnnualRevenue);
    public sealed record CreateDealDto(Guid AccountId, string Title, decimal Amount, string Stage);

    public sealed class TelemetryCapture : IDisposable
    {
        private readonly MeterListener _meterListener = new();
        private readonly ActivityListener _activityListener = new();
        private readonly ConcurrentDictionary<string, byte> _metricTagKeys = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<Dictionary<string, string?>> _recentTraces = new();

        public TelemetryCapture()
        {
            _meterListener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == MultiTenantTelemetry.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                foreach (var tag in tags) _metricTagKeys[tag.Key] = 0;
            });
            _meterListener.Start();

            _activityListener.ShouldListenTo = source => source.Name == MultiTenantTelemetry.SourceName;
            _activityListener.Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData;
            _activityListener.ActivityStopped = activity =>
            {
                var snapshot = activity.Tags.ToDictionary(kv => kv.Key, kv => kv.Value);
                _recentTraces.Enqueue(snapshot);
                while (_recentTraces.Count > 10 && _recentTraces.TryDequeue(out _)) { }
            };
            ActivitySource.AddActivityListener(_activityListener);
        }

        public IReadOnlyList<string> GetMetricTagKeys() => _metricTagKeys.Keys.OrderBy(k => k).ToList();
        public IReadOnlyList<Dictionary<string, string?>> GetRecentTraceTags() => _recentTraces.ToArray();

        public void Dispose()
        {
            _meterListener.Dispose();
            _activityListener.Dispose();
        }
    }

    internal static class CrmSeeder
    {
        public static readonly Guid AcmeId = Guid.Parse("01950000-0000-7000-8000-000000000001");
        public static readonly Guid NorthstarId = Guid.Parse("01950000-0000-7000-8000-000000000002");
        public static readonly Guid ZenithId = Guid.Parse("01950000-0000-7000-8000-000000000003");
        public static readonly Guid PausedId = Guid.Parse("01950000-0000-7000-8000-000000000004");
        public static readonly Guid ArchivedId = Guid.Parse("01950000-0000-7000-8000-000000000005");

        public static async Task SeedIfEmptyAsync(IServiceProvider rootServices)
        {
            using (var dirScope = rootServices.CreateScope())
            {
                var dirDb = dirScope.ServiceProvider.GetRequiredService<CrmDirectoryDbContext>();
                if (await dirDb.Tenants.AnyAsync().ConfigureAwait(false))
                {
                    return;
                }

                var now = DateTimeOffset.UtcNow;
                var tenants = new[]
                {
                    new LocalTenantRecord { TenantId = AcmeId, Slug = "acme-corp", DisplayName = "Acme Corporation", Status = "Active", IsolationMode = "SchemaPerTenant", Tier = "enterprise", MetadataVersion = 1, UpdatedAtUtc = now },
                    new LocalTenantRecord { TenantId = NorthstarId, Slug = "northstar-io", DisplayName = "Northstar Labs", Status = "Active", IsolationMode = "SharedDatabase", Tier = "pro", MetadataVersion = 1, UpdatedAtUtc = now },
                    new LocalTenantRecord { TenantId = ZenithId, Slug = "zenith-labs", DisplayName = "Zenith Analytics", Status = "ReadOnly", IsolationMode = "SharedDatabase", Tier = "starter", MetadataVersion = 1, UpdatedAtUtc = now },
                    new LocalTenantRecord { TenantId = PausedId, Slug = "paused-co", DisplayName = "Paused Retail Ltd", Status = "Suspended", IsolationMode = "SharedDatabase", Tier = "starter", MetadataVersion = 1, UpdatedAtUtc = now },
                    new LocalTenantRecord { TenantId = ArchivedId, Slug = "archived-co", DisplayName = "Archived Legacy Inc", Status = "Archived", IsolationMode = "SharedDatabase", Tier = "starter", MetadataVersion = 1, UpdatedAtUtc = now }
                };
                dirDb.Tenants.AddRange(tenants);
                dirDb.Memberships.AddRange(
                    new UserTenantMembership { SubjectId = "alice@acme-corp.local", TenantId = AcmeId, Role = "member" },
                    new UserTenantMembership { SubjectId = "alice2@acme-corp.local", TenantId = AcmeId, Role = "member" },
                    new UserTenantMembership { SubjectId = "bob@northstar-io.local", TenantId = NorthstarId, Role = "member" },
                    new UserTenantMembership { SubjectId = "maya@multi.local", TenantId = AcmeId, Role = "member" },
                    new UserTenantMembership { SubjectId = "maya@multi.local", TenantId = NorthstarId, Role = "member" },
                    new UserTenantMembership { SubjectId = "viewer@zenith-labs.local", TenantId = ZenithId, Role = "member" },
                    new UserTenantMembership { SubjectId = "user@paused-co.local", TenantId = PausedId, Role = "member" },
                    new UserTenantMembership { SubjectId = "user@archived-co.local", TenantId = ArchivedId, Role = "member" }
                );
                await dirDb.SaveChangesAsync().ConfigureAwait(false);

                var tenantScopeFactory = rootServices.GetRequiredService<ITenantScopeFactory>();

                // Seed each tenant in its own fresh DI scope / DbContext (immutable DbContext binding!).
                using (var acmeScope = rootServices.CreateScope())
                using (tenantScopeFactory.BeginScope(TenantContext.FromMetadata(ToMeta(tenants[0]), "seed-acme", true, now)))
                {
                    var db = acmeScope.ServiceProvider.GetRequiredService<CrmDbContext>();
                    db.Accounts.AddRange(
                        new Account { Id = Guid.Parse("01951000-0000-7000-8000-000000000001"), Name = "Globex Industrial", Industry = "Manufacturing", AnnualRevenue = 4_200_000, CreatedAtUtc = now },
                        new Account { Id = Guid.Parse("01951000-0000-7000-8000-000000000002"), Name = "Old Acme Prospect", Industry = "Logistics", AnnualRevenue = 350_000, IsDeleted = true, CreatedAtUtc = now });
                    db.Deals.Add(new Deal { Id = Guid.CreateVersion7(), AccountId = Guid.Parse("01951000-0000-7000-8000-000000000001"), Title = "Global Renewal FY27", Amount = 240_000, Stage = "Negotiation", CreatedAtUtc = now });
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }

                using (var nsScope = rootServices.CreateScope())
                using (tenantScopeFactory.BeginScope(TenantContext.FromMetadata(ToMeta(tenants[1]), "seed-ns", true, now)))
                {
                    var db = nsScope.ServiceProvider.GetRequiredService<CrmDbContext>();
                    db.Accounts.AddRange(
                        new Account { Id = Guid.Parse("01952000-0000-7000-8000-000000000001"), Name = "Helios BioLabs", Industry = "Healthcare", AnnualRevenue = 2_800_000, CreatedAtUtc = now },
                        new Account { Id = Guid.Parse("01952000-0000-7000-8000-000000000002"), Name = "Confidential Northstar Deleted", Industry = "Defense", AnnualRevenue = 9_100_000, IsDeleted = true, CreatedAtUtc = now });
                    db.Deals.Add(new Deal { Id = Guid.CreateVersion7(), AccountId = Guid.Parse("01952000-0000-7000-8000-000000000001"), Title = "Enterprise Lab Suite", Amount = 510_000, Stage = "Proposal", CreatedAtUtc = now });
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }
            }
        }

        private static TenantMetadata ToMeta(LocalTenantRecord r) =>
            new(
                TenantId.From(r.TenantId),
                TenantSlug.Parse(r.Slug, CultureInfo.InvariantCulture),
                r.DisplayName,
                Enum.Parse<TenantStatus>(r.Status),
                Enum.Parse<IsolationMode>(r.IsolationMode),
                r.Tier,
                r.MetadataVersion,
                new TenantStorageDescriptor(Enum.Parse<IsolationMode>(r.IsolationMode)),
                r.UpdatedAtUtc);
    }
}
