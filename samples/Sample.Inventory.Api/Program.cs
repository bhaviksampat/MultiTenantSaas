using Microsoft.EntityFrameworkCore;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.AspNetCore;
using MultiTenantSaas.AspNetCore.Endpoints;
using MultiTenantSaas.BackgroundJobs;
using MultiTenantSaas.Caching;
using MultiTenantSaas.EntityFrameworkCore;
using Sample.Inventory.Api;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuthentication();
builder.Services.AddAuthorization();

// EXACT same plug-and-play wrapper powering a completely different domain (Inventory)!
builder.Services
    .AddMultiTenantSaas()
    .WithResolution(r => r
        .FromJwtClaim("tid")
        .FromRoute("tenant")
        .FromHeader("X-Tenant-Id"))
    .WithTenantRateLimiting();

builder.Services.AddMultiTenantEfCore();
builder.Services.AddMultiTenantCaching();
builder.Services.AddMultiTenantBackgroundJobs();
builder.Services.AddSingleton<ITenantStore, SampleInventoryTenantStore>();

builder.Services.AddDbContext<InventoryDbContext>((sp, options) =>
    options.UseSqlite("Data Source=inventory.db").UseMultiTenantSaas(sp));

var app = builder.Build();

app.UseRouting();
app.UseAuthentication();
app.UseMultiTenantSaas();
app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { service = "inventory", status = "ok" })).AsGlobalEndpoint();

app.MapGet("/api/products", async (InventoryDbContext db, CancellationToken ct) =>
    Results.Ok(await db.Products.AsNoTracking().ToListAsync(ct).ConfigureAwait(false)));

app.MapPost("/api/products", async (CreateProductRequest req, InventoryDbContext db, CancellationToken ct) =>
{
    var product = new InventoryProduct { Id = Guid.CreateVersion7(), Sku = req.Sku, Quantity = req.Quantity };
    db.Products.Add(product);
    await db.SaveChangesAsync(ct).ConfigureAwait(false);
    return Results.Created($"/api/products/{product.Id}", product);
});

app.MapPost("/api/products/restock", async (RestockRequest req, InventoryDbContext db, ITenantContextAccessor accessor, CancellationToken ct) =>
{
    var updated = await db.Products
        .Where(p => p.Sku == req.Sku)
        .ExecuteUpdateForTenantAsync(accessor, s => s.SetProperty(p => p.Quantity, p => p.Quantity + req.Delta), ct)
        .ConfigureAwait(false);

    return Results.Ok(new { updated });
});

app.Run();

namespace Sample.Inventory.Api
{
    public sealed record CreateProductRequest(string Sku, int Quantity);
    public sealed record RestockRequest(string Sku, int Delta);

    public sealed class InventoryProduct : ITenantMutableScoped, ISoftDeletable
    {
        public Guid Id { get; set; }
        public TenantId TenantId { get; set; }
        public required string Sku { get; set; }
        public int Quantity { get; set; }
        public bool IsDeleted { get; set; }
    }

    public sealed class InventoryDbContext(DbContextOptions<InventoryDbContext> options, ITenantContextAccessor tenantContextAccessor)
        : MultiTenantDbContextBase(options, tenantContextAccessor)
    {
        public DbSet<InventoryProduct> Products => Set<InventoryProduct>();
    }

    internal sealed class SampleInventoryTenantStore : ITenantStore
    {
        public ValueTask<TenantMetadata?> FindByIdAsync(TenantId tenantId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<TenantMetadata?>(null);

        public ValueTask<TenantMetadata?> FindBySlugAsync(TenantSlug slug, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<TenantMetadata?>(null);

        public ValueTask<IReadOnlyList<TenantId>> ListActiveIdsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<TenantId>>(Array.Empty<TenantId>());
    }
}
