using Microsoft.EntityFrameworkCore;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.AspNetCore;
using MultiTenantSaas.AspNetCore.Endpoints;
using MultiTenantSaas.Caching;
using MultiTenantSaas.EntityFrameworkCore;
using MultiTenantSaas.Observability;
using Sample.Crm.Api;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuthentication();
builder.Services.AddAuthorization();

builder.Services
    .AddMultiTenantSaas()
    .WithResolution(r => r
        .FromJwtClaim("tid")
        .FromSubdomain("crm.example.com")
        .FromHeader("X-Tenant-Id"))
    .WithTenantRateLimiting();

builder.Services.AddMultiTenantEfCore();
builder.Services.AddMultiTenantCaching();
builder.Services.AddSingleton<MultiTenantTelemetry>();
builder.Services.AddSingleton<ITenantStore, SampleCrmTenantStore>();

builder.Services.AddDbContext<CrmDbContext>((sp, options) =>
    options.UseSqlite("Data Source=crm.db").UseMultiTenantSaas(sp));

var app = builder.Build();

app.UseRouting();
app.UseAuthentication();   // Step 1: Authenticate first
app.UseMultiTenantSaas();  // Steps 2-8: Resolve -> Validate -> Authorize -> Conflict Check -> Establish -> Dispose
app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { service = "crm", status = "ok" })).AsGlobalEndpoint();

// Domain endpoints: ZERO manual Where(x => x.TenantId == ...) or manual TenantId assignment!
app.MapGet("/api/accounts", async (CrmDbContext db, ITenantCache cache, CancellationToken ct) =>
{
    var accounts = await cache.GetOrCreateAsync(
        "accounts:list",
        async token => await db.Accounts.AsNoTracking().ToListAsync(token).ConfigureAwait(false),
        cancellationToken: ct).ConfigureAwait(false);
    return Results.Ok(accounts);
});

app.MapPost("/api/accounts", async (CreateAccountRequest req, CrmDbContext db, ITenantCache cache, ITenantContextAccessor ctx, CancellationToken ct) =>
{
    var account = new CrmAccount { Id = Guid.CreateVersion7(), Name = req.Name, Industry = req.Industry };
    db.Accounts.Add(account);
    await db.SaveChangesAsync(ct).ConfigureAwait(false);
    cache.Remove("accounts:list");
    return Results.Created($"/api/accounts/{account.Id}", new { account.Id, account.Name, tenant = ctx.Required.TenantSlug.Value });
});

app.Run();

namespace Sample.Crm.Api
{
    public sealed record CreateAccountRequest(string Name, string Industry);

    /// <summary>Pure CRM entity — explicitly declares tenant scope and soft-delete, zero plumbing.</summary>
    public sealed class CrmAccount : ITenantMutableScoped, ISoftDeletable
    {
        public Guid Id { get; set; }
        public TenantId TenantId { get; set; }
        public required string Name { get; set; }
        public required string Industry { get; set; }
        public bool IsDeleted { get; set; }
    }

    public sealed class CrmDbContext(DbContextOptions<CrmDbContext> options, ITenantContextAccessor tenantContextAccessor)
        : MultiTenantDbContextBase(options, tenantContextAccessor)
    {
        public DbSet<CrmAccount> Accounts => Set<CrmAccount>();
    }

    internal sealed class SampleCrmTenantStore : ITenantStore
    {
        public ValueTask<TenantMetadata?> FindByIdAsync(TenantId tenantId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<TenantMetadata?>(null);

        public ValueTask<TenantMetadata?> FindBySlugAsync(TenantSlug slug, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<TenantMetadata?>(null);

        public ValueTask<IReadOnlyList<TenantId>> ListActiveIdsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<TenantId>>(Array.Empty<TenantId>());
    }
}
