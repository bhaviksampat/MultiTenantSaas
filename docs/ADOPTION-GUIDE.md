# MultiTenantSaas — Developer Adoption Guide (NuGet Only)

Adopt **`MultiTenantSaas`** into any ordinary ASP.NET Core 10 application without copying tenant boilerplate or modifying your domain model.

## 1. Install the Packages
Configure your feed (for local evaluation, point `nuget.config` to `demos/local-feed/` with `packageSourceMapping`):
```xml
<ItemGroup>
  <PackageReference Include="MultiTenantSaas.AspNetCore" Version="1.0.2-demo.1" />
  <PackageReference Include="MultiTenantSaas.EntityFrameworkCore" Version="1.0.2-demo.1" />
  <PackageReference Include="MultiTenantSaas.Caching" Version="1.0.2-demo.1" />
  <PackageReference Include="MultiTenantSaas.BackgroundJobs" Version="1.0.2-demo.1" />
  <PackageReference Include="MultiTenantSaas.Observability" Version="1.0.2-demo.1" />
  <PackageReference Include="MultiTenantSaas.Analyzers" Version="1.0.2-demo.1" PrivateAssets="all" />
</ItemGroup>
```

## 2. Declare Tenant Scope Explicitly on Entities
```csharp
public sealed class Invoice : ITenantMutableScoped, ISoftDeletable
{
    public Guid Id { get; set; }
    public TenantId TenantId { get; set; }
    public decimal Amount { get; set; }
    public bool IsDeleted { get; set; }
}

public sealed class BillingDbContext(
    DbContextOptions<BillingDbContext> options,
    ITenantContextAccessor tenantContextAccessor)
    : MultiTenantDbContextBase(options, tenantContextAccessor)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();
}
```
Existing `DbContext` types that cannot change base classes can implement `ITenantFilteredDbContext` and call `modelBuilder.ApplyMultiTenantSaas(this)` inside `OnModelCreating`.

## 3. Configure `Program.cs` (Critical JWT Note!)
```csharp
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // IMPORTANT for 1.0.2-demo.1: prevent remapping "tid" to the WS-Fed tenantid URI.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters { /* issuer, audience, key, lifetime */ };
    });

builder.Services
    .AddMultiTenantSaas()
    .WithPrincipalFactory<YourDbMembershipPrincipalFactory>() // Never trust raw JWT memberships alone in high-security apps
    .WithResolution(r => r.FromJwtClaim("tid").FromSubdomain("app.example.com").FromHeader("X-Tenant-Id"))
    .WithTenantRateLimiting();

builder.Services.AddMultiTenantEfCore();
builder.Services.AddMultiTenantCaching();
builder.Services.AddDbContext<BillingDbContext>((sp, opts) =>
    opts.UseSqlServer(connStr).UseMultiTenantSaas(sp, enableSqlServerSessionContextRls: true));

app.UseRouting();
app.UseAuthentication();   // Step 1: MUST run before UseMultiTenantSaas()
app.UseMultiTenantSaas();  // Steps 2–8: Resolve -> Status -> Conflict -> AuthZ -> Context -> Execute -> Dispose
app.UseRateLimiter();
```

## 4. What You Do *Not* Write Anymore
- No manual `Where(x => x.TenantId == currentTenant)` in queries.
- No manual `entity.TenantId = currentTenant` on inserts.
- No cache key prefixing logic (`ITenantCache` prefixes `t:{tenantId}:v{version}:{key}` and enforces entry/byte quotas).
- No implicit `AsyncLocal` guesses in background jobs (always serialize `TenantWorkItemEnvelope.Create(...)`).

## 5. Rules Enforced by `MultiTenantSaas.Analyzers`
| Diagnostic | Meaning | Safe Pattern |
|---|---|---|
| `MT001` | Parameterless `IgnoreQueryFilters()` disables `TenantFilter` | Use `IgnoreQueryFilters([TenantQueryFilterNames.SoftDeleteFilter])` |
| `MT002` | Raw `IMemoryCache` / `IDistributedCache` risks cross-tenant collision | Inject `ITenantCache` |
| `MT003` | Direct `ExecuteUpdate`/`ExecuteDelete` bypasses `SaveChangesInterceptor` | Use `ExecuteUpdateForTenantAsync` / `ExecuteDeleteForTenantAsync` |
| `MT004` | Raw SQL bypasses EF query filters | Protect with SQL Server RLS + review |
