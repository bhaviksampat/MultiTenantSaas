using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Demo.ControlPlane.Web;
using Demo.ControlPlane.Web.Auditing;
using Demo.ControlPlane.Web.Data;
using Demo.ControlPlane.Web.Outbox;
using Demo.ControlPlane.Web.Security;
using Demo.ControlPlane.Web.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Core;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(sp =>
    new ControlPlaneRuntimeState(sp.GetRequiredService<IConfiguration>()["ControlPlane:WebhookSecret"]));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IAuditHeadAnchorProvider>(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var anchorPath = cfg["ControlPlane:AnchorFilePath"]
        ?? Path.Combine(env.ContentRootPath, "audit-anchor.json");
    return new DevFileAuditHeadAnchorProvider(anchorPath, sp.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton<MultiTenantSaas.Abstractions.Auditing.ITenantAuditSink, SqliteTenantAuditSink>();
builder.Services.AddSingleton<AuditChainVerifier>();
builder.Services.AddHttpClient("webhook-dispatcher", c => c.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddMultiTenantSaasCore();
builder.Services.AddDbContext<ControlPlaneDbContext>((sp, opts) =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var dbPath = cfg["ControlPlane:DatabasePath"]
        ?? Path.Combine(env.ContentRootPath, "controlplane.db");
    opts.UseSqlite($"Data Source={dbPath}");
});
builder.Services.AddScoped<ControlPlaneService>();
builder.Services.AddSingleton<OutboxDispatcherProcessor>();
builder.Services.AddHostedService<OutboxBackgroundWorker>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<ControlPlaneRuntimeState>((options, state) =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = ControlPlaneRuntimeState.JwtIssuer,
            ValidateAudience = true,
            ValidAudience = ControlPlaneRuntimeState.JwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(state.JwtSigningKey),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(10)
        };
    });

builder.Services.AddAuthorization();

var app = builder.Build();

// Ensure fresh isolated DB and seed demo tenants on startup.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
    await db.Database.EnsureCreatedAsync().ConfigureAwait(false);
    await scope.ServiceProvider.GetRequiredService<ControlPlaneService>().SeedIfEmptyAsync().ConfigureAwait(false);
}

// Security headers (strict CSP — zero inline scripts/styles!)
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
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { service = "Demo.ControlPlane.Web", status = "ok", version = "1.0.2-demo.1" }));

// Development-only JWT token issuer (uses ephemeral CSPRNG key, never exposed to browser).
app.MapPost("/demo/auth/token", (DemoTokenRequest req, ControlPlaneRuntimeState state, TimeProvider time) =>
{
    var role = req.Persona == "data-plane-member" ? "data-plane-member" : "control-plane-admin";
    var subject = role == "control-plane-admin" ? "ops-admin@platform.local" : "member@acme-corp.local";
    var now = time.GetUtcNow();
    var expires = now.AddMinutes(30);

    var claims = new[]
    {
        new Claim(JwtRegisteredClaimNames.Sub, subject),
        new Claim(ClaimTypes.Name, subject),
        new Claim(ClaimTypes.Role, role),
        new Claim("role", role),
        new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
    };

    var credentials = new SigningCredentials(
        new SymmetricSecurityKey(state.JwtSigningKey),
        SecurityAlgorithms.HmacSha256);

    var jwt = new JwtSecurityToken(
        issuer: ControlPlaneRuntimeState.JwtIssuer,
        audience: ControlPlaneRuntimeState.JwtAudience,
        claims: claims,
        notBefore: now.UtcDateTime,
        expires: expires.UtcDateTime,
        signingCredentials: credentials);

    var token = new JwtSecurityTokenHandler().WriteToken(jwt);
    return Results.Ok(new { token, subject, role, expiresAtUtc = expires, warning = "DEV DEMO ONLY — ephemeral CSPRNG key." });
});

// HMAC-authenticated service-to-service authoritative state endpoint (called by Data Plane apps!).
app.MapGet("/internal/tenants/{id:guid}/state", async (
    Guid id,
    HttpContext httpContext,
    ControlPlaneDbContext db,
    ControlPlaneRuntimeState state,
    TimeProvider time,
    CancellationToken ct) =>
{
    var ts = httpContext.Request.Headers[HmacWebhookSigner.TimestampHeader].ToString();
    var nonce = httpContext.Request.Headers[HmacWebhookSigner.NonceHeader].ToString();
    var sig = httpContext.Request.Headers[HmacWebhookSigner.SignatureHeader].ToString();

    var (accepted, error) = await HmacWebhookSigner.VerifyWithReplayProtectionAsync(
        db,
        state.WebhookSigningKey,
        httpContext.Request.Method,
        httpContext.Request.Path.Value ?? "/",
        ts,
        nonce,
        [],
        sig,
        TimeSpan.FromSeconds(60),
        time.GetUtcNow(),
        ct).ConfigureAwait(false);

    if (!accepted)
    {
        return Results.Problem(title: "Webhook/Service Authentication Failed", detail: error, statusCode: StatusCodes.Status401Unauthorized);
    }

    var record = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.TenantId == id, ct).ConfigureAwait(false);
    if (record is null)
    {
        return Results.NotFound();
    }

    return Results.Ok(new
    {
        record.TenantId,
        record.Slug,
        record.Status,
        record.MetadataVersion,
        record.Tier,
        record.IsolationMode,
        verifiedAtUtc = time.GetUtcNow()
    });
});

// Protected Control Plane API — strictly requires control-plane-admin JWT role!
var platform = app.MapGroup("/platform")
    .AddEndpointFilter(async (ctx, next) =>
    {
        var user = ctx.HttpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return Results.Problem(title: "Authentication Required", detail: "Valid Control Plane JWT required.", statusCode: StatusCodes.Status401Unauthorized);
        }

        if (!user.IsInRole("control-plane-admin"))
        {
            return Results.Problem(
                title: "Control Plane Access Denied",
                detail: "Requires role 'control-plane-admin'. Data Plane identities are strictly forbidden.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        return await next(ctx).ConfigureAwait(false);
    });

platform.MapGet("/tenants", async (ControlPlaneService svc, CancellationToken ct) =>
    Results.Ok(await svc.ListTenantsAsync(ct).ConfigureAwait(false)));

platform.MapPost("/tenants", async (ProvisionRequest req, ControlPlaneService svc, HttpContext http, CancellationToken ct) =>
{
    try
    {
        var actor = http.User.Identity?.Name ?? "unknown";
        var (tenant, wasReplay) = await svc.ProvisionAsync(req, actor, ct).ConfigureAwait(false);
        return Results.Created($"/platform/tenants/{tenant.TenantId}", new { tenant, wasIdempotentReplay = wasReplay });
    }
    catch (ControlPlaneConflictException ex)
    {
        return Results.Problem(title: "Tenant Conflict", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
    }
    catch (TenantAuditPersistenceException ex)
    {
        return Results.Problem(title: "Audit FailClosed Abort", detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError);
    }
    catch (Exception ex) when (ex is FormatException or ArgumentException)
    {
        return Results.Problem(title: "Invalid Tenant Request", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
    }
});

platform.MapPost("/tenants/{id:guid}/status", async (Guid id, TransitionRequest req, ControlPlaneService svc, HttpContext http, CancellationToken ct) =>
{
    try
    {
        var actor = http.User.Identity?.Name ?? "unknown";
        var updated = await svc.TransitionStatusAsync(id, req, actor, http.TraceIdentifier, ct).ConfigureAwait(false);
        return Results.Ok(updated);
    }
    catch (ControlPlaneConflictException ex)
    {
        return Results.Problem(title: "Version Conflict", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
    }
    catch (TenantStateTransitionException ex)
    {
        return Results.Problem(title: "Illegal Lifecycle Transition", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
    }
    catch (TenantResolutionException ex)
    {
        return Results.Problem(title: "Tenant Not Found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
    }
    catch (TenantAuditPersistenceException ex)
    {
        return Results.Problem(title: "Audit FailClosed Abort", detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError);
    }
    catch (Exception ex) when (ex is FormatException or ArgumentException)
    {
        return Results.Problem(title: "Invalid Transition Request", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
    }
});

platform.MapGet("/audit", async (ControlPlaneDbContext db, CancellationToken ct) =>
    Results.Ok(await db.AuditEntries.AsNoTracking().OrderByDescending(e => e.SequenceNumber).Take(100).ToListAsync(ct).ConfigureAwait(false)));

platform.MapGet("/audit/verify", async (ControlPlaneDbContext db, AuditChainVerifier verifier, CancellationToken ct) =>
    Results.Ok(await verifier.VerifyAsync(db, ct).ConfigureAwait(false)));

platform.MapGet("/outbox", async (ControlPlaneDbContext db, CancellationToken ct) =>
{
    var items = await db.OutboxMessages.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
    return Results.Ok(items.OrderByDescending(o => o.CreatedAtUtc).Take(100));
});

platform.MapPost("/outbox/process-now", async (OutboxDispatcherProcessor processor, CancellationToken ct) =>
{
    var count = await processor.ProcessDueAsync(ct).ConfigureAwait(false);
    return Results.Ok(new { processed = count });
});

platform.MapGet("/bypass", async (ControlPlaneDbContext db, CancellationToken ct) =>
{
    var items = await db.BypassGrants.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
    return Results.Ok(items.OrderByDescending(g => g.IssuedAtUtc));
});

platform.MapPost("/bypass", async (IssueBypassRequest req, ControlPlaneService svc, HttpContext http, CancellationToken ct) =>
{
    try
    {
        var actor = http.User.Identity?.Name ?? "unknown";
        var grant = await svc.IssueBypassAsync(req, actor, http.TraceIdentifier, ct).ConfigureAwait(false);
        return Results.Created($"/platform/bypass/{grant.GrantId}", grant);
    }
    catch (TenantBypassDeniedException ex)
    {
        return Results.Problem(title: "Bypass Denied", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
    }
    catch (TenantAuditPersistenceException ex)
    {
        return Results.Problem(title: "Audit FailClosed Abort", detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError);
    }
});

platform.MapDelete("/bypass/{grantId:guid}", async (Guid grantId, ControlPlaneService svc, HttpContext http, CancellationToken ct) =>
{
    try
    {
        var actor = http.User.Identity?.Name ?? "unknown";
        var revoked = await svc.RevokeBypassAsync(grantId, actor, http.TraceIdentifier, ct).ConfigureAwait(false);
        return Results.Ok(revoked);
    }
    catch (KeyNotFoundException ex)
    {
        return Results.Problem(title: "Bypass Grant Not Found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
    }
    catch (TenantAuditPersistenceException ex)
    {
        return Results.Problem(title: "Audit FailClosed Abort", detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError);
    }
});

platform.MapPost("/bypass/{grantId:guid}/use", async (Guid grantId, UseBypassRequest req, ControlPlaneService svc, HttpContext http, CancellationToken ct) =>
{
    try
    {
        var actor = http.User.Identity?.Name ?? "unknown";
        var grant = await svc.UseBypassAsync(grantId, req, actor, http.TraceIdentifier, ct).ConfigureAwait(false);
        return Results.Ok(grant);
    }
    catch (TenantBypassDeniedException ex)
    {
        return Results.Problem(title: "Bypass Rejected", detail: ex.Message, statusCode: StatusCodes.Status403Forbidden);
    }
    catch (TenantAuditPersistenceException ex)
    {
        return Results.Problem(title: "Audit FailClosed Abort", detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError);
    }
});

platform.MapGet("/controls", (ControlPlaneRuntimeState state) =>
    Results.Ok(new { state.SimulateAuditOutage, state.DisableWebhookDelivery }));

platform.MapPost("/controls", (ControlPlaneToggleRequest req, ControlPlaneRuntimeState state) =>
{
    if (req.SimulateAuditOutage.HasValue) state.SimulateAuditOutage = req.SimulateAuditOutage.Value;
    if (req.DisableWebhookDelivery.HasValue) state.DisableWebhookDelivery = req.DisableWebhookDelivery.Value;
    return Results.Ok(new { state.SimulateAuditOutage, state.DisableWebhookDelivery });
});

app.Run();

public partial class Program;

namespace Demo.ControlPlane.Web
{
    public sealed record DemoTokenRequest(string Persona);
    public sealed record ControlPlaneToggleRequest(bool? SimulateAuditOutage, bool? DisableWebhookDelivery);
}
