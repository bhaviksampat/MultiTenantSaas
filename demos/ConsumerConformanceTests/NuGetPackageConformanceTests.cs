using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.AspNetCore;
using MultiTenantSaas.AspNetCore.Resolution;
using MultiTenantSaas.Caching;
using MultiTenantSaas.ControlPlane;
using MultiTenantSaas.Core;
using MultiTenantSaas.Core.Auditing;
using MultiTenantSaas.Core.Authorization;
using MultiTenantSaas.Core.Context;
using MultiTenantSaas.Core.Lifecycle;
using MultiTenantSaas.Core.Options;
using MultiTenantSaas.Core.Primitives;
using MultiTenantSaas.EntityFrameworkCore;

namespace ConsumerConformanceTests;

/// <summary>
/// Gate 2 Package Consumer Conformance Suite: verifies all core security guarantees consuming
/// strictly the packed <c>1.0.2-demo.1</c> NuGet packages from the isolated local feed.
/// </summary>
public sealed class NuGetPackageConformanceTests
{
    private static readonly UuidV7TenantIdGenerator IdGen = new();

    [Fact]
    public void ZeroProjectReferencesToSrcAcrossAllDemosProjects()
    {
        const string demosRoot = @"C:\Projects\MultiTenantSaas\demos";
        var csprojFiles = Directory.GetFiles(demosRoot, "*.csproj", SearchOption.AllDirectories);
        Assert.NotEmpty(csprojFiles);

        foreach (var file in csprojFiles)
        {
            var xml = File.ReadAllText(file);
            Assert.DoesNotContain(@"\src\", xml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/src/", xml, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void LifecycleMatrixAll64TransitionsMatchFrozenAdr006Spec()
    {
        var expected = new Dictionary<TenantStatus, HashSet<TenantStatus>>
        {
            [TenantStatus.Pending] = [TenantStatus.Provisioning, TenantStatus.Failed, TenantStatus.Archived],
            [TenantStatus.Provisioning] = [TenantStatus.Active, TenantStatus.Failed, TenantStatus.Suspended],
            [TenantStatus.Active] = [TenantStatus.Suspended, TenantStatus.ReadOnly, TenantStatus.Offboarding],
            [TenantStatus.Suspended] = [TenantStatus.Active, TenantStatus.ReadOnly, TenantStatus.Offboarding],
            [TenantStatus.ReadOnly] = [TenantStatus.Active, TenantStatus.Suspended, TenantStatus.Offboarding],
            [TenantStatus.Offboarding] = [TenantStatus.Archived, TenantStatus.Failed],
            [TenantStatus.Failed] = [TenantStatus.Pending, TenantStatus.Provisioning, TenantStatus.Archived],
            [TenantStatus.Archived] = []
        };

        var allStatuses = Enum.GetValues<TenantStatus>();
        foreach (var from in allStatuses)
        {
            foreach (var to in allStatuses)
            {
                var shouldAllow = expected[from].Contains(to);
                Assert.Equal(shouldAllow, TenantLifecyclePolicy.CanTransition(from, to));

                var current = MakeTenant("matrix-co", from, version: 1);
                if (shouldAllow)
                {
                    var next = TenantLifecycleStateMachine.Transition(current, to, 1, DateTimeOffset.UtcNow);
                    Assert.Equal(to, next.Status);
                    Assert.Equal(2, next.MetadataVersion);
                }
                else
                {
                    Assert.Throws<TenantStateTransitionException>(() =>
                        TenantLifecycleStateMachine.Transition(current, to, 1, DateTimeOffset.UtcNow));
                }
            }
        }
    }

    [Fact]
    public async Task SoftDeleteBlindSpotAllFiveRulesPassOnRealSqlite()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var services = new ServiceCollection();
        services.AddMultiTenantSaasCore();
        services.AddMultiTenantEfCore();
        services.AddDbContext<ConformanceDbContext>((sp, opts) => opts.UseSqlite(conn).UseMultiTenantSaas(sp));

        await using var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<ITenantScopeFactory>();
        var accessor = sp.GetRequiredService<ITenantContextAccessor>();

        using (var init = sp.CreateScope())
        {
            await init.ServiceProvider.GetRequiredService<ConformanceDbContext>().Database.EnsureCreatedAsync();
        }

        var acme = MakeTenant("acme-corp");
        var northstar = MakeTenant("northstar-io");
        var northstarDeletedId = Guid.CreateVersion7();

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(acme, "c1", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<ConformanceDbContext>();
            db.Records.Add(new ConformanceRecord { Id = Guid.CreateVersion7(), Name = "Acme-Active" });
            db.Records.Add(new ConformanceRecord { Id = Guid.CreateVersion7(), Name = "Acme-Deleted", IsDeleted = true });
            await db.SaveChangesAsync();
        }

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(northstar, "c2", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<ConformanceDbContext>();
            db.Records.Add(new ConformanceRecord { Id = Guid.CreateVersion7(), Name = "Northstar-Active" });
            db.Records.Add(new ConformanceRecord { Id = northstarDeletedId, Name = "Northstar-Deleted", IsDeleted = true });
            await db.SaveChangesAsync();
        }

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(acme, "c3", true, DateTimeOffset.UtcNow)))
        {
            // Rule 4: Ordinary query excludes deleted records.
            using (var s = sp.CreateScope())
            {
                var db = s.ServiceProvider.GetRequiredService<ConformanceDbContext>();
                var names = await db.Records.AsNoTracking().Select(r => r.Name).ToListAsync();
                Assert.Equal(["Acme-Active"], names);
            }

            // Rules 1 & 2: Explicitly disabling SoftDeleteFilter reveals Acme-Deleted, NEVER Northstar-Deleted.
            using (var s = sp.CreateScope())
            {
                var db = s.ServiceProvider.GetRequiredService<ConformanceDbContext>();
                var names = await db.Records
                    .IgnoreQueryFilters([TenantQueryFilterNames.SoftDeleteFilter])
                    .AsNoTracking()
                    .Select(r => r.Name)
                    .OrderBy(n => n)
                    .ToListAsync();
                Assert.Equal(["Acme-Active", "Acme-Deleted"], names);
            }

            // Rule 3: Acme cannot modify Northstar's deleted record.
            using (var s = sp.CreateScope())
            {
                var db = s.ServiceProvider.GetRequiredService<ConformanceDbContext>();
                db.Records.Update(new ConformanceRecord
                {
                    Id = northstarDeletedId,
                    TenantId = northstar.TenantId,
                    Name = "Tampered",
                    IsDeleted = false
                });
                await Assert.ThrowsAsync<TenantAuthorizationException>(() => db.SaveChangesAsync());
            }

            // Rule 5: Bulk delete even with SoftDeleteFilter disabled touches ONLY Acme's records.
            using (var s = sp.CreateScope())
            {
                var db = s.ServiceProvider.GetRequiredService<ConformanceDbContext>();
                var affected = await db.Records
                    .IgnoreQueryFilters([TenantQueryFilterNames.SoftDeleteFilter])
                    .ExecuteDeleteForTenantAsync(accessor);
                Assert.Equal(2, affected);
            }
        }

        // Northstar's active AND deleted records remain intact.
        using (scopeFactory.BeginScope(TenantContext.FromMetadata(northstar, "c4", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<ConformanceDbContext>();
            var names = await db.Records
                .IgnoreQueryFilters([TenantQueryFilterNames.SoftDeleteFilter])
                .AsNoTracking()
                .Select(r => r.Name)
                .OrderBy(n => n)
                .ToListAsync();
            Assert.Equal(["Northstar-Active", "Northstar-Deleted"], names);
        }
    }

    [Fact]
    public async Task CacheQuotasHoldUnderConcurrentWritesWithoutCrossTenantReads()
    {
        await using var sp = new ServiceCollection().AddMultiTenantSaasCore().BuildServiceProvider();
        var accessor = sp.GetRequiredService<ITenantContextAccessor>();
        var scopeFactory = sp.GetRequiredService<ITenantScopeFactory>();
        var metadataCache = sp.GetRequiredService<ITenantMetadataCache>();

        using var cache = new QuotaEnforcingTenantCache(accessor, metadataCache, new InMemoryTenantInvalidationBus(), new TenantCacheOptions
        {
            DefaultMaxEntriesPerTenant = 10,
            DefaultMaxBytesPerTenant = 1024
        });

        var tenantA = MakeTenant("cache-a");
        var tenantB = MakeTenant("cache-b");

        var quotaHits = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, 40), async (i, ct) =>
        {
            using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantA, $"ca-{i}", true, DateTimeOffset.UtcNow)))
            {
                try
                {
                    await cache.StoreAsync($"k-{i}", $"v-{i}", cancellationToken: ct);
                }
                catch (TenantCacheQuotaExceededException)
                {
                    Interlocked.Increment(ref quotaHits);
                }
            }
        });

        Assert.Equal(10, cache.GetUsage(tenantA.TenantId).EntryCount);
        Assert.Equal(30, quotaHits);

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantB, "cb", true, DateTimeOffset.UtcNow)))
        {
            Assert.False(cache.TryGet<string>("k-0", out _));
            await cache.StoreAsync("k-0", "tenant-b-secret");
            Assert.True(cache.TryGet<string>("k-0", out var val));
            Assert.Equal("tenant-b-secret", val);
        }
    }

    [Fact]
    public async Task HttpPipelineConflictBeforeAuthZAndAuditFailClosedVerifiedViaNuGet()
    {
        var store = new InMemoryTenantRegistry();
        var acme = MakeTenant("acme-http");
        var northstar = MakeTenant("northstar-http");
        await store.UpsertAsync(acme);
        await store.UpsertAsync(northstar);

        var apiKeys = new StaticApiKeyResolver();
        apiKeys.Register("key-northstar", northstar.TenantId);

        using var host = await new HostBuilder()
            .ConfigureWebHost(wb =>
            {
                wb.UseTestServer();
                wb.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<ITenantStore>(store);
                    services.AddSingleton<IApiKeyTenantResolver>(apiKeys);
                    services.AddAuthentication(ConformanceAuth.SchemeName)
                        .AddScheme<AuthenticationSchemeOptions, ConformanceAuth>(ConformanceAuth.SchemeName, _ => { });
                    services.AddAuthorization();
                    services.AddMultiTenantSaas()
                        .WithResolution(r => r
                            .FromJwtClaim("tid")
                            .FromApiKey<StaticApiKeyResolver>()
                            .FromHeader("X-Tenant-Id"));
                });
                wb.Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseMultiTenantSaas();
                    app.UseEndpoints(ep => ep.MapGet("/data", (ITenantContextAccessor a) => Results.Ok(a.Required.TenantSlug.Value)));
                });
            })
            .StartAsync();

        var client = host.GetTestClient();

        // Conflicting authoritative identities (JWT=acme, API Key=northstar) rejected with 403.
        using var conflictReq = new HttpRequestMessage(HttpMethod.Get, "/data");
        conflictReq.Headers.Add("X-Demo-Tid", acme.TenantId.ToString());
        conflictReq.Headers.Add("X-Api-Key", "key-northstar");
        using var conflictResp = await client.SendAsync(conflictReq);
        Assert.Equal(HttpStatusCode.Forbidden, conflictResp.StatusCode);

        // Audit FailClosed on BypassGrant.
        using var failingAudit = new TenantAuditDispatcher(
            new FailingSink(),
            Options.Create(new MultiTenantSaasCoreOptions { AuditFailurePolicy = AuditFailurePolicy.FailClosed }),
            NullLogger<TenantAuditDispatcher>.Instance);
        var bypass = new DefaultBypassAuthorizationService(Options.Create(new MultiTenantSaasCoreOptions()), failingAudit);
        var admin = new TenantPrincipalContext(true, "ops", true, new HashSet<TenantId>(), ["platform-admin"]);
        await Assert.ThrowsAsync<TenantAuditPersistenceException>(() =>
            bypass.AuthorizeBypassAsync(admin, "incident", null, TimeSpan.FromMinutes(5)).AsTask());
    }

    [Fact]
    public async Task Level2SqlServerLocalDbRlsVerifiedThroughNuGetPackage()
    {
        const string masterCs = "Server=(localdb)\\MSSQLLocalDB;Database=master;Integrated Security=true;TrustServerCertificate=true;";
        var dbName = $"NuGetRlsGate2_{Guid.NewGuid():N}";
        var dbCs = $"Server=(localdb)\\MSSQLLocalDB;Database={dbName};Integrated Security=true;TrustServerCertificate=true;Pooling=true;Max Pool Size=1;";
        var tenantA = Guid.CreateVersion7();
        var tenantB = Guid.CreateVersion7();

        await using (var master = new SqlConnection(masterCs))
        {
            await master.OpenAsync();
            await ExecAsync(master, $"CREATE DATABASE [{dbName}];");
        }

        try
        {
            await using (var conn = new SqlConnection(dbCs))
            {
                await conn.OpenAsync();
                await ExecAsync(conn, "CREATE TABLE [dbo].[Docs] ([Id] UNIQUEIDENTIFIER PRIMARY KEY, [TenantId] UNIQUEIDENTIFIER NOT NULL, [Title] NVARCHAR(50) NOT NULL);");
                await using (var ins = new SqlCommand("INSERT INTO [dbo].[Docs] VALUES (NEWID(), @a, N'DocA'), (NEWID(), @b, N'DocB');", conn))
                {
                    ins.Parameters.Add(new SqlParameter("@a", SqlDbType.UniqueIdentifier) { Value = tenantA });
                    ins.Parameters.Add(new SqlParameter("@b", SqlDbType.UniqueIdentifier) { Value = tenantB });
                    await ins.ExecuteNonQueryAsync();
                }

                foreach (var batch in SqlServerRlsPolicyGenerator.GenerateSecurityPolicyBatches("dbo", "Docs"))
                {
                    await ExecAsync(conn, batch);
                }

                await ExecAsync(conn, "CREATE ROLE [rt_role]; GRANT SELECT, INSERT, UPDATE, DELETE ON [dbo].[Docs] TO [rt_role];");
                await ExecAsync(conn, SqlServerRlsPolicyGenerator.GenerateRoleHardeningVerificationSql("rt_role"));
                await ExecAsync(conn, "CREATE USER [rt_user] WITHOUT LOGIN; ALTER ROLE [rt_role] ADD MEMBER [rt_user];");
            }

            // Missing context -> 0 rows
            await using (var c0 = new SqlConnection(dbCs))
            {
                await c0.OpenAsync();
                await ExecAsync(c0, "EXECUTE AS USER = 'rt_user';");
                try { Assert.Empty(await QueryTitlesAsync(c0)); }
                finally { await ExecAsync(c0, "REVERT;"); }
            }

            // Tenant A -> ONLY DocA; raw INSERT for B blocked; @read_only prevents tampering
            await using (var cA = new SqlConnection(dbCs))
            {
                await cA.OpenAsync();
                await ExecAsync(cA, "EXECUTE AS USER = 'rt_user';");
                try
                {
                    await using var setA = new SqlCommand("EXEC sys.sp_set_session_context @key = N'tenant_id', @value = @id, @read_only = 1;", cA);
                    setA.Parameters.Add(new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = tenantA });
                    await setA.ExecuteNonQueryAsync();

                    Assert.Equal(["DocA"], await QueryTitlesAsync(cA));
                    await Assert.ThrowsAsync<SqlException>(async () =>
                    {
                        await using var bad = new SqlCommand("INSERT INTO [dbo].[Docs] VALUES (NEWID(), @b, N'Evil');", cA);
                        bad.Parameters.Add(new SqlParameter("@b", SqlDbType.UniqueIdentifier) { Value = tenantB });
                        await bad.ExecuteNonQueryAsync();
                    });
                }
                finally { await ExecAsync(cA, "REVERT;"); }
            }

            // Pooled reuse without context -> 0 rows (no leak!)
            await using (var cReuse = new SqlConnection(dbCs))
            {
                await cReuse.OpenAsync();
                await ExecAsync(cReuse, "EXECUTE AS USER = 'rt_user';");
                try { Assert.Empty(await QueryTitlesAsync(cReuse)); }
                finally { await ExecAsync(cReuse, "REVERT;"); }
            }
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(masterCs);
            await master.OpenAsync();
            await ExecAsync(master, $"IF DB_ID(N'{dbName}') IS NOT NULL BEGIN ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{dbName}]; END");
        }
    }

    private static TenantMetadata MakeTenant(string slug, TenantStatus status = TenantStatus.Active, long version = 1) =>
        new(
            IdGen.NewId(),
            TenantSlug.Parse(slug, CultureInfo.InvariantCulture),
            slug,
            status,
            IsolationMode.SharedDatabase,
            "pro",
            version,
            new TenantStorageDescriptor(IsolationMode.SharedDatabase),
            DateTimeOffset.UtcNow);

    private static async Task ExecAsync(SqlConnection conn, string sql)
    {
        await using var cmd = new SqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> QueryTitlesAsync(SqlConnection conn)
    {
        var list = new List<string>();
        await using var cmd = new SqlCommand("SELECT [Title] FROM [dbo].[Docs] ORDER BY [Title];", conn);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(r.GetString(0));
        return list;
    }

    public sealed class ConformanceRecord : ITenantMutableScoped, ISoftDeletable
    {
        public Guid Id { get; set; }
        public TenantId TenantId { get; set; }
        public required string Name { get; set; }
        public bool IsDeleted { get; set; }
    }

    public sealed class ConformanceDbContext(DbContextOptions<ConformanceDbContext> options, ITenantContextAccessor accessor)
        : MultiTenantDbContextBase(options, accessor)
    {
        public DbSet<ConformanceRecord> Records => Set<ConformanceRecord>();
    }

    private sealed class StaticApiKeyResolver : IApiKeyTenantResolver
    {
        private readonly ConcurrentDictionary<string, TenantId> _keys = new(StringComparer.Ordinal);
        public void Register(string key, TenantId id) => _keys[key] = id;
        public ValueTask<TenantId?> ResolveTenantByApiKeyAsync(string apiKey, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<TenantId?>(_keys.TryGetValue(apiKey, out var id) ? id : null);
    }

    private sealed class FailingSink : ITenantAuditSink
    {
        public ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("Audit store unavailable"));
    }

    private sealed class ConformanceAuth(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "ConformanceAuth";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Demo-Tid", out var tid) || string.IsNullOrWhiteSpace(tid[0]))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new[] { new Claim("sub", "demo-user"), new Claim("tid", tid[0]!) };
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName)));
        }
    }
}
