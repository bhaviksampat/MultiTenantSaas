using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Caching;
using MultiTenantSaas.ControlPlane;
using MultiTenantSaas.Core;
using MultiTenantSaas.Core.Auditing;
using MultiTenantSaas.Core.Authorization;
using MultiTenantSaas.Core.Context;
using MultiTenantSaas.Core.Options;
using MultiTenantSaas.Core.Primitives;
using MultiTenantSaas.EntityFrameworkCore;

namespace MultiTenantSaas.IsolationTests;

/// <summary>
/// Dedicated Lifecycle &amp; Resource Exhaustion suite covering acceptance criteria #26–#30:
/// immutable DbContext lifetime, stale context-pool reuse rejection, resource isolation under exhaustion,
/// provisioning lock contention, and synchronous durable audit confirmation before admin success.
/// </summary>
public sealed class LifecycleAndExhaustionTests
{
    private static readonly UuidV7TenantIdGenerator IdGen = new();

    private static TenantMetadata MakeTenant(string slug) =>
        new(
            IdGen.NewId(),
            TenantSlug.Parse(slug, CultureInfo.InvariantCulture),
            slug,
            TenantStatus.Active,
            IsolationMode.SharedDatabase,
            "starter",
            1,
            new TenantStorageDescriptor(IsolationMode.SharedDatabase),
            DateTimeOffset.UtcNow);

    [Fact]
    public async Task DbContext_CannotSwitchTenantIdentity_DuringLifetime_OrBeReusedStale()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddMultiTenantSaasCore();
        services.AddMultiTenantEfCore();
        services.AddDbContext<LifetimeDbContext>((sp, opts) => opts.UseSqlite(connection).UseMultiTenantSaas(sp));

        await using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<ITenantScopeFactory>();

        using (var initScope = provider.CreateScope())
        {
            await initScope.ServiceProvider.GetRequiredService<LifetimeDbContext>().Database.EnsureCreatedAsync();
        }

        var tenantA = MakeTenant("lifetime-a");
        var tenantB = MakeTenant("lifetime-b");

        // Hold a single DbContext instance across an illegal tenant switch (simulates stale context pooling too).
        using var singleScope = provider.CreateScope();
        var db = singleScope.ServiceProvider.GetRequiredService<LifetimeDbContext>();

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantA, "c-a", true, DateTimeOffset.UtcNow)))
        {
            db.Notes.Add(new Note { Id = Guid.CreateVersion7(), Text = "Owned-by-A" });
            await db.SaveChangesAsync();

            var rows = await db.Notes.AsNoTracking().ToListAsync();
            Assert.Single(rows);
        }

        // Now switch ambient context to Tenant B and try reusing the SAME DbContext instance!
        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantB, "c-b", true, DateTimeOffset.UtcNow)))
        {
            await Assert.ThrowsAsync<TenantAuthorizationException>(() => db.Notes.AsNoTracking().ToListAsync());

            db.Notes.Add(new Note { Id = Guid.CreateVersion7(), Text = "Should-Fail" });
            await Assert.ThrowsAsync<TenantAuthorizationException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task ResourceExhaustion_ByNoisyTenant_DoesNotStarveHealthyTenant()
    {
        await using var sp = new ServiceCollection().AddMultiTenantSaasCore().BuildServiceProvider();
        var accessor = sp.GetRequiredService<ITenantContextAccessor>();
        var scopeFactory = sp.GetRequiredService<ITenantScopeFactory>();
        var metadataCache = sp.GetRequiredService<ITenantMetadataCache>();

        var noisy = MakeTenant("noisy-exhaust");
        var healthy = MakeTenant("healthy-neighbor");

        // 1. Cache quota exhaustion by noisy tenant does NOT impact healthy tenant.
        using var cache = new QuotaEnforcingTenantCache(accessor, metadataCache, new InMemoryTenantInvalidationBus(), new TenantCacheOptions
        {
            DefaultMaxEntriesPerTenant = 2,
            DefaultMaxBytesPerTenant = 64
        });

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(noisy, "n1", true, DateTimeOffset.UtcNow)))
        {
            await cache.StoreAsync("a", "1");
            await cache.StoreAsync("b", "2");
            await Assert.ThrowsAsync<TenantCacheQuotaExceededException>(() => cache.StoreAsync("c", "3"));
        }

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(healthy, "h1", true, DateTimeOffset.UtcNow)))
        {
            await cache.StoreAsync("a", "ok");
            Assert.True(cache.TryGet<string>("a", out var value));
            Assert.Equal("ok", value);
        }

        // 2. Connection pool exhaustion by noisy tenant does NOT prevent healthy tenant from acquiring capacity.
        using var governor = new TenantConnectionPoolGovernor(new TenantPoolGovernorOptions
        {
            GlobalMaxActiveConnections = 4,
            PerTenantMaxActiveConnections = 1,
            AcquisitionTimeout = TimeSpan.FromMilliseconds(40)
        });

        using var noisyLease = await governor.AcquireAsync(noisy.TenantId);
        await Assert.ThrowsAsync<TimeoutException>(() => governor.AcquireAsync(noisy.TenantId));

        using var healthyLease = await governor.AcquireAsync(healthy.TenantId);
        Assert.NotNull(healthyLease);
    }

    [Fact]
    public async Task SecuritySensitiveAdminOps_CannotReportSuccess_WhenAuditSinkFails()
    {
        var registry = new InMemoryTenantRegistry();
        using var lockProvider = new InMemoryTenantLockProvider();
        using var failingDispatcher = new TenantAuditDispatcher(
            new AlwaysFailingAuditSink(),
            Options.Create(new MultiTenantSaasCoreOptions { AuditFailurePolicy = AuditFailurePolicy.FailClosed }),
            NullLogger<TenantAuditDispatcher>.Instance);

        var orchestrator = new TenantProvisioningOrchestrator(
            registry,
            IdGen,
            lockProvider,
            Array.Empty<IProvisioningStep>(),
            failingDispatcher);

        // 1. Provisioning cannot report success when audit confirmation fails.
        await Assert.ThrowsAsync<TenantAuditPersistenceException>(() =>
            orchestrator.ProvisionAsync(
                new ProvisionTenantRequest("audit-fail-co", "Audit Fail", IsolationMode.SharedDatabase, "starter", "idem-af-1"),
                "cp-admin"));

        // 2. Bypass grant cannot report success when audit confirmation fails.
        var bypassService = new DefaultBypassAuthorizationService(
            Options.Create(new MultiTenantSaasCoreOptions()),
            failingDispatcher);
        var admin = new TenantPrincipalContext(true, "admin-1", true, new HashSet<TenantId>(), ["platform-admin"]);
        await Assert.ThrowsAsync<TenantAuditPersistenceException>(() =>
            bypassService.AuthorizeBypassAsync(admin, "Incident #999", null, TimeSpan.FromMinutes(5)).AsTask());

        // 3. Status change cannot report success when audit confirmation fails (even if dispatcher defaults to BufferAndAlert!).
        var seeded = MakeTenant("audit-status-co");
        await registry.UpsertAsync(seeded);
        using var bufferedDefaultDispatcher = new TenantAuditDispatcher(
            new AlwaysFailingAuditSink(),
            Options.Create(new MultiTenantSaasCoreOptions { AuditFailurePolicy = AuditFailurePolicy.BufferAndAlert }),
            NullLogger<TenantAuditDispatcher>.Instance);
        var bufferedOrchestrator = new TenantProvisioningOrchestrator(
            registry,
            IdGen,
            lockProvider,
            Array.Empty<IProvisioningStep>(),
            bufferedDefaultDispatcher);

        await Assert.ThrowsAsync<TenantAuditPersistenceException>(() =>
            bufferedOrchestrator.ChangeStatusAsync(seeded.TenantId, TenantStatus.Suspended, seeded.MetadataVersion, "cp-admin", "Billing lapse"));
    }

    [Fact]
    public async Task ProvisioningLockContention_ConcurrentSameIdempotencyKey_ExecutesStepsOnce()
    {
        var registry = new InMemoryTenantRegistry();
        using var lockProvider = new InMemoryTenantLockProvider();
        using var audit = new TenantAuditDispatcher(
            new NoOpAuditSink(),
            Options.Create(new MultiTenantSaasCoreOptions()),
            NullLogger<TenantAuditDispatcher>.Instance);

        var countingStep = new CountingStep();
        var orchestrator = new TenantProvisioningOrchestrator(
            registry,
            IdGen,
            lockProvider,
            [countingStep],
            audit);

        var req = new ProvisionTenantRequest("idem-contention", "Contention Co", IsolationMode.SharedDatabase, "pro", "same-key-1");

        var results = await Task.WhenAll(
            orchestrator.ProvisionAsync(req, "cp-1"),
            orchestrator.ProvisionAsync(req, "cp-2"),
            orchestrator.ProvisionAsync(req, "cp-3"));

        Assert.Equal(1, countingStep.ExecutionCount);
        Assert.Single(results, r => !r.WasIdempotentReplay);
        Assert.Equal(2, results.Count(r => r.WasIdempotentReplay));
        Assert.Single(results.Select(r => r.Tenant.TenantId).Distinct());
    }

    public sealed class Note : ITenantMutableScoped
    {
        public Guid Id { get; set; }
        public TenantId TenantId { get; set; }
        public required string Text { get; set; }
    }

    public sealed class LifetimeDbContext(DbContextOptions<LifetimeDbContext> options, ITenantContextAccessor accessor)
        : MultiTenantDbContextBase(options, accessor)
    {
        public DbSet<Note> Notes => Set<Note>();
    }

    private sealed class CountingStep : IProvisioningStep
    {
        private int _count;
        public int ExecutionCount => _count;
        public string Name => "counting-step";

        public async Task ExecuteAsync(TenantMetadata tenant, CancellationToken cancellationToken = default)
        {
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _count);
        }

        public Task CompensateAsync(TenantMetadata tenant, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class AlwaysFailingAuditSink : ITenantAuditSink
    {
        public ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("Durable audit store offline."));
    }

    private sealed class NoOpAuditSink : ITenantAuditSink
    {
        public ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }
}
