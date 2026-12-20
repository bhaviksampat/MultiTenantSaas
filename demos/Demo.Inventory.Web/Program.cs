using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using Demo.Inventory.Web;
using Demo.Inventory.Web.Data;
using Demo.Inventory.Web.Domain;
using Demo.Inventory.Web.Integration;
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
    var strict = !string.Equals(cfg["Inventory:StrictAuthoritativeStateCheck"], "false", StringComparison.OrdinalIgnoreCase);
    return new InventoryRuntimeState(cfg["Inventory:WebhookSecret"], strict, cfg["Inventory:ControlPlaneBaseUrl"]);
});

builder.Services.AddSingleton<MultiTenantTelemetry>();
builder.Services.AddHttpClient("controlplane-state", c => c.Timeout = TimeSpan.FromSeconds(3));

builder.Services.AddDbContext<InventoryPlatformDbContext>((sp, opts) =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var path = cfg["Inventory:PlatformDatabasePath"] ?? Path.Combine(env.ContentRootPath, "inventory-platform.db");
    opts.UseSqlite($"Data Source={path}");
});

builder.Services.AddDbContext<InventoryDbContext>((sp, opts) =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var path = cfg["Inventory:DatabasePath"] ?? Path.Combine(env.ContentRootPath, "inventory.db");
    opts.UseSqlite($"Data Source={path}").UseMultiTenantSaas(sp);
});

builder.Services.AddSingleton<ITenantStore, SqliteInventoryTenantStore>();
builder.Services.AddSingleton<AuthoritativeTenantVerifier>();
builder.Services.AddSingleton<DurableJobProcessor>();
builder.Services.AddHostedService<DurableJobBackgroundWorker>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<InventoryRuntimeState>((options, state) =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = InventoryRuntimeState.JwtIssuer,
            ValidateAudience = true,
            ValidAudience = InventoryRuntimeState.JwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(state.JwtSigningKey),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };
    });
builder.Services.AddAuthorization();

builder.Services
    .AddMultiTenantSaas()
    .WithPrincipalFactory<InventoryPrincipalFactory>()
    .WithResolution(r => r
        .FromJwtClaim("tid")
        .FromHeader("X-Tenant-Id")
        .FromRoute("tenant"))
    .WithTenantRateLimiting();

builder.Services.AddMultiTenantEfCore();
builder.Services.AddMultiTenantCaching();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var platDb = scope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
    var invDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
    await platDb.Database.EnsureCreatedAsync().ConfigureAwait(false);
    await invDb.Database.EnsureCreatedAsync().ConfigureAwait(false);
    await InventorySeeder.SeedIfEmptyAsync(app.Services).ConfigureAwait(false);
}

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

app.UseMultiTenantSaas();
app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { service = "Demo.Inventory.Web", status = "ok", version = "1.0.2-demo.1" }))
    .AsGlobalEndpoint();

app.MapPost("/demo/auth/token", async (DemoInventoryTokenRequest req, InventoryPlatformDbContext db, InventoryRuntimeState state, TimeProvider time, CancellationToken ct) =>
{
    if (!app.Environment.IsDevelopment())
    {
        return Results.NotFound();
    }

    var tenants = await db.Tenants.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
    TenantId FindId(string slug) => TenantId.From(tenants.First(t => t.Slug == slug).TenantId);

    var (subject, tid, role) = req.Persona switch
    {
        "bob@northstar" => ("bob@northstar-io.local", FindId("northstar-io"), "member"),
        "zenith@readonly" => ("viewer@zenith-labs.local", FindId("zenith-labs"), "member"),
        "paused@suspended" => ("user@paused-co.local", FindId("paused-co"), "member"),
        "archived@co" => ("user@archived-co.local", FindId("archived-co"), "member"),
        _ => ("alice@acme-corp.local", FindId("acme-corp"), "member")
    };

    var now = time.GetUtcNow();
    var claims = new[]
    {
        new Claim(JwtRegisteredClaimNames.Sub, subject),
        new Claim("tid", tid.ToString()),
        new Claim(ClaimTypes.Role, role),
        new Claim("role", role),
        new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
    };

    var jwt = new JwtSecurityToken(
        issuer: InventoryRuntimeState.JwtIssuer,
        audience: InventoryRuntimeState.JwtAudience,
        claims: claims,
        notBefore: now.UtcDateTime,
        expires: now.AddMinutes(30).UtcDateTime,
        signingCredentials: new SigningCredentials(new SymmetricSecurityKey(state.JwtSigningKey), SecurityAlgorithms.HmacSha256));

    return Results.Ok(new { token = new JwtSecurityTokenHandler().WriteToken(jwt), subject, tid = tid.ToString(), role });
}).AsGlobalEndpoint();

app.MapPost("/internal/tenant-events/invalidate", async (
    HttpContext httpContext,
    InventoryPlatformDbContext platDb,
    ITenantMetadataCache metadataCache,
    ITenantCache tenantCache,
    InventoryRuntimeState state,
    TimeProvider time,
    CancellationToken ct) =>
{
    using var ms = new MemoryStream();
    await httpContext.Request.Body.CopyToAsync(ms, ct).ConfigureAwait(false);
    var bodyBytes = ms.ToArray();

    var ts = httpContext.Request.Headers[InventoryHmacHelper.TimestampHeader].ToString();
    var nonce = httpContext.Request.Headers[InventoryHmacHelper.NonceHeader].ToString();
    var sig = httpContext.Request.Headers[InventoryHmacHelper.SignatureHeader].ToString();

    if (!InventoryHmacHelper.VerifySignature(state.WebhookSigningKey, httpContext.Request.Method, httpContext.Request.Path.Value ?? "/", ts, nonce, bodyBytes, sig, TimeSpan.FromSeconds(60), time.GetUtcNow(), out var err))
    {
        return Results.Problem(title: "Webhook Signature Invalid", detail: err, statusCode: StatusCodes.Status401Unauthorized);
    }

    if (await platDb.UsedNonces.AsNoTracking().AnyAsync(n => n.Nonce == nonce, ct).ConfigureAwait(false))
    {
        return Results.Problem(title: "Webhook Replay Rejected", detail: "Nonce already processed.", statusCode: StatusCodes.Status401Unauthorized);
    }

    platDb.UsedNonces.Add(new UsedWebhookNonce { Nonce = nonce, ExpiresAtUtc = time.GetUtcNow().AddMinutes(5) });

    var evt = JsonSerializer.Deserialize<JsonElement>(bodyBytes);
    var tenantGuid = evt.GetProperty("tenantId").GetGuid();
    var status = evt.GetProperty("status").GetString() ?? "Suspended";
    var version = evt.GetProperty("metadataVersion").GetInt64();

    var local = await platDb.Tenants.FirstOrDefaultAsync(t => t.TenantId == tenantGuid, ct).ConfigureAwait(false);
    if (local is not null && version >= local.MetadataVersion)
    {
        local.Status = status;
        local.MetadataVersion = version;
        local.UpdatedAtUtc = time.GetUtcNow();
        metadataCache.Invalidate(TenantId.From(tenantGuid), TenantSlug.Parse(local.Slug, CultureInfo.InvariantCulture));
        tenantCache.InvalidateTenant(TenantId.From(tenantGuid));
    }

    await platDb.SaveChangesAsync(ct).ConfigureAwait(false);
    return Results.Ok(new { invalidated = true, tenantId = tenantGuid, status, version });
}).AsGlobalEndpoint();

// Ordinary Warehouse Endpoints — ZERO manual Where(x => x.TenantId == ...) anywhere!
app.MapGet("/api/dashboard", async (InventoryDbContext db, InventoryPlatformDbContext platDb, ITenantContextAccessor ctx, CancellationToken ct) =>
{
    var tenant = ctx.Required;
    var products = await db.Products.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
    var warehouses = await db.Warehouses.AsNoTracking().CountAsync(ct).ConfigureAwait(false);
    var jobs = await platDb.Jobs.AsNoTracking().Where(j => j.TenantId == tenant.TenantId.Value).CountAsync(ct).ConfigureAwait(false);

    return Results.Ok(new
    {
        tenant = tenant.TenantSlug.Value,
        status = tenant.Status.ToString(),
        tier = tenant.Tier,
        metadataVersion = tenant.MetadataVersion,
        warehouses,
        totalSkus = products.Count,
        lowStockCount = products.Count(p => p.Quantity <= 5),
        inventoryValue = products.Sum(p => p.Quantity * p.UnitPrice),
        jobCount = jobs
    });
});

app.MapGet("/api/warehouses", async (InventoryDbContext db, CancellationToken ct) =>
    Results.Ok(await db.Warehouses.AsNoTracking().OrderBy(w => w.Code).ToListAsync(ct).ConfigureAwait(false)));

app.MapGet("/api/products", async (InventoryDbContext db, CancellationToken ct) =>
    Results.Ok(await db.Products.AsNoTracking().OrderBy(p => p.Sku).ToListAsync(ct).ConfigureAwait(false)));

app.MapPost("/api/products", async (CreateProductDto dto, InventoryDbContext db, InventoryPlatformDbContext platDb, ITenantContextAccessor ctx, TimeProvider time, CancellationToken ct) =>
{
    var product = new Product
    {
        Id = Guid.CreateVersion7(),
        WarehouseId = dto.WarehouseId,
        Sku = dto.Sku.Trim().ToUpperInvariant(),
        Name = dto.Name.Trim(),
        Quantity = dto.Quantity,
        UnitPrice = dto.UnitPrice
    };
    db.Products.Add(product);
    await db.SaveChangesAsync(ct).ConfigureAwait(false);

    platDb.AuditEntries.Add(new InventoryAuditRecord
    {
        Id = Guid.CreateVersion7(),
        TenantId = ctx.Required.TenantId.Value,
        EventType = "inventory.product.created",
        ActorId = "tenant-user",
        Outcome = "Allowed",
        Detail = $"Created SKU {product.Sku}.",
        OccurredAtUtc = time.GetUtcNow()
    });
    await platDb.SaveChangesAsync(ct).ConfigureAwait(false);

    return Results.Created($"/api/products/{product.Id}", product);
});

app.MapPost("/api/products/bulk-restock", async (BulkRestockDto dto, InventoryDbContext db, InventoryPlatformDbContext platDb, ITenantContextAccessor accessor, TimeProvider time, CancellationToken ct) =>
{
    var affected = await db.Products
        .ExecuteUpdateForTenantAsync(accessor, s => s.SetProperty(p => p.Quantity, p => p.Quantity + dto.Delta), ct)
        .ConfigureAwait(false);

    platDb.AuditEntries.Add(new InventoryAuditRecord
    {
        Id = Guid.CreateVersion7(),
        TenantId = accessor.Required.TenantId.Value,
        EventType = "inventory.products.bulk_restock",
        ActorId = "tenant-user",
        Outcome = "Executed",
        Detail = $"Bulk restocked {affected} SKUs by +{dto.Delta}.",
        OccurredAtUtc = time.GetUtcNow()
    });
    await platDb.SaveChangesAsync(ct).ConfigureAwait(false);

    return Results.Ok(new { affectedRows = affected, delta = dto.Delta });
});

app.MapPost("/api/products/bulk-delete-empty", async (InventoryDbContext db, InventoryPlatformDbContext platDb, ITenantContextAccessor accessor, TimeProvider time, CancellationToken ct) =>
{
    var affected = await db.Products
        .Where(p => p.Quantity <= 0)
        .ExecuteDeleteForTenantAsync(accessor, ct)
        .ConfigureAwait(false);

    platDb.AuditEntries.Add(new InventoryAuditRecord
    {
        Id = Guid.CreateVersion7(),
        TenantId = accessor.Required.TenantId.Value,
        EventType = "inventory.products.bulk_delete_empty",
        ActorId = "tenant-user",
        Outcome = "Executed",
        Detail = $"Bulk deleted {affected} out-of-stock SKUs.",
        OccurredAtUtc = time.GetUtcNow()
    });
    await platDb.SaveChangesAsync(ct).ConfigureAwait(false);

    return Results.Ok(new { affectedRows = affected });
});

app.MapGet("/api/audit", async (InventoryPlatformDbContext platDb, ITenantContextAccessor ctx, CancellationToken ct) =>
{
    var tid = ctx.Required.TenantId.Value;
    var items = await platDb.AuditEntries.AsNoTracking().Where(a => a.TenantId == tid).ToListAsync(ct).ConfigureAwait(false);
    return Results.Ok(items.OrderByDescending(a => a.OccurredAtUtc).Take(50));
});

app.MapGet("/api/jobs", async (InventoryPlatformDbContext platDb, ITenantContextAccessor ctx, CancellationToken ct) =>
{
    var tid = ctx.Required.TenantId.Value;
    var items = await platDb.Jobs.AsNoTracking().Where(j => j.TenantId == tid).ToListAsync(ct).ConfigureAwait(false);
    return Results.Ok(items.OrderByDescending(j => j.CreatedAtUtc).Take(50));
});

app.MapPost("/api/jobs/restock", async (EnqueueRestockDto dto, DurableJobProcessor processor, ITenantContextAccessor ctx, HttpContext http, CancellationToken ct) =>
{
    var actor = http.User.FindFirstValue("sub") ?? "tenant-user";
    var result = await processor.EnqueueRestockAsync(ctx.Required, dto.Sku, dto.Delta, dto.IdempotencyKey, actor, ct).ConfigureAwait(false);
    return result.SkippedDuplicate
        ? Results.Ok(result)
        : Results.Created($"/api/jobs/{result.Job.Id}", result);
});

app.MapPost("/api/jobs/process-pending", async (DurableJobProcessor processor, CancellationToken ct) =>
    Results.Ok(await processor.ProcessPendingJobsAsync(ct).ConfigureAwait(false)));

app.MapPost("/api/jobs/fanout", async (DurableJobProcessor processor, HttpContext http, CancellationToken ct) =>
{
    var actor = http.User.FindFirstValue("sub") ?? "tenant-user";
    return Results.Ok(await processor.RunFanOutAsync(actor, ct).ConfigureAwait(false));
});

app.Run();

public partial class Program;

namespace Demo.Inventory.Web
{
    public sealed record DemoInventoryTokenRequest(string Persona);
    public sealed record CreateProductDto(Guid WarehouseId, string Sku, string Name, int Quantity, decimal UnitPrice);
    public sealed record BulkRestockDto(int Delta);
    public sealed record EnqueueRestockDto(string Sku, int Delta, string IdempotencyKey);

    internal static class InventorySeeder
    {
        public static readonly Guid AcmeId = Guid.Parse("01950000-0000-7000-8000-000000000001");
        public static readonly Guid NorthstarId = Guid.Parse("01950000-0000-7000-8000-000000000002");
        public static readonly Guid ZenithId = Guid.Parse("01950000-0000-7000-8000-000000000003");
        public static readonly Guid PausedId = Guid.Parse("01950000-0000-7000-8000-000000000004");
        public static readonly Guid ArchivedId = Guid.Parse("01950000-0000-7000-8000-000000000005");

        public static async Task SeedIfEmptyAsync(IServiceProvider rootServices)
        {
            using var dirScope = rootServices.CreateScope();
            var platDb = dirScope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
            if (await platDb.Tenants.AnyAsync().ConfigureAwait(false))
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
            platDb.Tenants.AddRange(tenants);
            platDb.Memberships.AddRange(
                new UserTenantMembership { SubjectId = "alice@acme-corp.local", TenantId = AcmeId, Role = "member" },
                new UserTenantMembership { SubjectId = "bob@northstar-io.local", TenantId = NorthstarId, Role = "member" },
                new UserTenantMembership { SubjectId = "viewer@zenith-labs.local", TenantId = ZenithId, Role = "member" },
                new UserTenantMembership { SubjectId = "user@paused-co.local", TenantId = PausedId, Role = "member" },
                new UserTenantMembership { SubjectId = "user@archived-co.local", TenantId = ArchivedId, Role = "member" }
            );
            await platDb.SaveChangesAsync().ConfigureAwait(false);

            var scopeFactory = rootServices.GetRequiredService<ITenantScopeFactory>();

            using (var s1 = rootServices.CreateScope())
            using (scopeFactory.BeginScope(TenantContext.FromMetadata(ToMeta(tenants[0]), "seed-acme-inv", true, now)))
            {
                var db = s1.ServiceProvider.GetRequiredService<InventoryDbContext>();
                var wh = new Warehouse { Id = Guid.Parse("01961000-0000-7000-8000-000000000001"), Code = "WH-EAST", Location = "Newark, NJ" };
                db.Warehouses.Add(wh);
                db.Products.AddRange(
                    new Product { Id = Guid.CreateVersion7(), WarehouseId = wh.Id, Sku = "ACME-100", Name = "Industrial Valve", Quantity = 20, UnitPrice = 149.99m },
                    new Product { Id = Guid.CreateVersion7(), WarehouseId = wh.Id, Sku = "ACME-EMPTY", Name = "Discontinued Gasket", Quantity = 0, UnitPrice = 12.50m });
                await db.SaveChangesAsync().ConfigureAwait(false);
            }

            using (var s2 = rootServices.CreateScope())
            using (scopeFactory.BeginScope(TenantContext.FromMetadata(ToMeta(tenants[1]), "seed-ns-inv", true, now)))
            {
                var db = s2.ServiceProvider.GetRequiredService<InventoryDbContext>();
                var wh = new Warehouse { Id = Guid.Parse("01962000-0000-7000-8000-000000000001"), Code = "WH-WEST", Location = "Seattle, WA" };
                db.Warehouses.Add(wh);
                db.Products.AddRange(
                    new Product { Id = Guid.CreateVersion7(), WarehouseId = wh.Id, Sku = "NS-200", Name = "Sensor Array", Quantity = 5, UnitPrice = 320.00m },
                    new Product { Id = Guid.CreateVersion7(), WarehouseId = wh.Id, Sku = "NS-EMPTY", Name = "Legacy Probe", Quantity = 0, UnitPrice = 45.00m });
                await db.SaveChangesAsync().ConfigureAwait(false);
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
