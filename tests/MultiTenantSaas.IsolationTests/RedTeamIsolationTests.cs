using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.BackgroundJobs;
using MultiTenantSaas.Caching;
using MultiTenantSaas.ControlPlane;
using MultiTenantSaas.Core;
using MultiTenantSaas.Core.Auditing;
using MultiTenantSaas.Core.Context;
using MultiTenantSaas.Core.Lifecycle;
using MultiTenantSaas.Core.Metadata;
using MultiTenantSaas.Core.Options;
using MultiTenantSaas.Core.Primitives;
using MultiTenantSaas.EntityFrameworkCore;
using MultiTenantSaas.Observability;

namespace MultiTenantSaas.IsolationTests;

public sealed class RedTeamIsolationTests
{
    private static readonly UuidV7TenantIdGenerator IdGen = new();

    private static TenantMetadata MakeTenant(string slug, TenantStatus status = TenantStatus.Active, string tier = "starter", long version = 1) =>
        new(
            IdGen.NewId(),
            TenantSlug.Parse(slug, CultureInfo.InvariantCulture),
            slug,
            status,
            IsolationMode.SharedDatabase,
            tier,
            version,
            new TenantStorageDescriptor(IsolationMode.SharedDatabase),
            DateTimeOffset.UtcNow);

    private static (SqliteConnection Connection, ServiceProvider Provider) CreateSqliteFixture()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        var services = new ServiceCollection();
        services.AddMultiTenantSaasCore();
        services.AddMultiTenantEfCore();
        services.AddSingleton<ITenantAuditSink, NullAuditSink>();
        services.AddSingleton<InMemoryTenantRegistry>();
        services.AddSingleton<ITenantStore>(sp => sp.GetRequiredService<InMemoryTenantRegistry>());
        services.AddDbContext<RedTeamDbContext>((sp, opts) =>
            opts.UseSqlite(connection).UseMultiTenantSaas(sp));

        var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RedTeamDbContext>();
        db.Database.EnsureCreated();
        return (connection, provider);
    }

    [Fact]
    public async Task EfCoreNamedFilters_DisablingSoftDelete_NeverLeaksOtherTenant()
    {
        var (connection, sp) = CreateSqliteFixture();
        await using var _ = connection;
        await using var __ = sp;

        var tenantA = MakeTenant("tenant-a");
        var tenantB = MakeTenant("tenant-b");
        var scopeFactory = sp.GetRequiredService<ITenantScopeFactory>();

        // Seed Tenant A (1 active + 1 soft-deleted) and Tenant B (1 active + 1 soft-deleted)
        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantA, "c-a", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();
            db.Invoices.Add(new TestInvoice { Id = Guid.CreateVersion7(), Label = "A-Active" });
            db.Invoices.Add(new TestInvoice { Id = Guid.CreateVersion7(), Label = "A-Deleted", IsDeleted = true });
            await db.SaveChangesAsync();
        }

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantB, "c-b", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();
            db.Invoices.Add(new TestInvoice { Id = Guid.CreateVersion7(), Label = "B-Active" });
            db.Invoices.Add(new TestInvoice { Id = Guid.CreateVersion7(), Label = "B-Deleted", IsDeleted = true });
            await db.SaveChangesAsync();
        }

        // Query as Tenant A: normal sees only A-Active; disabling ONLY SoftDeleteFilter sees A-Active + A-Deleted, NEVER Tenant B!
        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantA, "c-a2", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();

            var normal = await db.Invoices.AsNoTracking().Select(x => x.Label).ToListAsync();
            Assert.Equal(["A-Active"], normal);

            var includingDeleted = await db.Invoices
                .IgnoreQueryFilters([TenantQueryFilterNames.SoftDeleteFilter])
                .AsNoTracking()
                .Select(x => x.Label)
                .OrderBy(x => x)
                .ToListAsync();

            Assert.Equal(["A-Active", "A-Deleted"], includingDeleted);
            Assert.DoesNotContain(includingDeleted, l => l.StartsWith("B-", StringComparison.Ordinal));
        }

        // Missing tenant context MUST fail closed (0 rows).
        using (var s = sp.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();
            var leaked = await db.Invoices.AsNoTracking().ToListAsync();
            Assert.Empty(leaked);
        }
    }

    [Fact]
    public async Task SaveChangesInterceptor_BlocksDetachedCrossTenantMutation_AndCrossTenantInsert()
    {
        var (connection, sp) = CreateSqliteFixture();
        await using var _ = connection;
        await using var __ = sp;

        var tenantA = MakeTenant("tenant-a");
        var tenantB = MakeTenant("tenant-b");
        var scopeFactory = sp.GetRequiredService<ITenantScopeFactory>();

        Guid tenantBInvoiceId = Guid.CreateVersion7();
        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantB, "c-b", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();
            db.Invoices.Add(new TestInvoice { Id = tenantBInvoiceId, Label = "B-Original" });
            await db.SaveChangesAsync();
        }

        // Attack as Tenant A: craft detached entity with Tenant B's ID and try to modify/delete or insert as B.
        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantA, "c-a", true, DateTimeOffset.UtcNow)))
        {
            using var s1 = sp.CreateScope();
            var db1 = s1.ServiceProvider.GetRequiredService<RedTeamDbContext>();
            var crafted = new TestInvoice { Id = tenantBInvoiceId, TenantId = tenantB.TenantId, Label = "PWNED" };
            db1.Invoices.Update(crafted);
            await Assert.ThrowsAsync<TenantAuthorizationException>(() => db1.SaveChangesAsync());

            using var s2 = sp.CreateScope();
            var db2 = s2.ServiceProvider.GetRequiredService<RedTeamDbContext>();
            db2.Invoices.Add(new TestInvoice { Id = Guid.CreateVersion7(), TenantId = tenantB.TenantId, Label = "SPOOFED-INSERT" });
            await Assert.ThrowsAsync<TenantAuthorizationException>(() => db2.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task BulkOperations_OnlyMutateActiveTenant()
    {
        var (connection, sp) = CreateSqliteFixture();
        await using var _ = connection;
        await using var __ = sp;

        var tenantA = MakeTenant("tenant-a");
        var tenantB = MakeTenant("tenant-b");
        var scopeFactory = sp.GetRequiredService<ITenantScopeFactory>();
        var accessor = sp.GetRequiredService<ITenantContextAccessor>();

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantA, "c-a", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();
            db.Invoices.Add(new TestInvoice { Id = Guid.CreateVersion7(), Label = "A-1" });
            await db.SaveChangesAsync();
        }

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantB, "c-b", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();
            db.Invoices.Add(new TestInvoice { Id = Guid.CreateVersion7(), Label = "B-1" });
            await db.SaveChangesAsync();
        }

        // Bulk update & delete as Tenant A must touch 0 rows of Tenant B.
        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantA, "c-a", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();
            var updated = await db.Invoices.ExecuteUpdateForTenantAsync(accessor, u => u.SetProperty(i => i.Label, "A-Updated"));
            Assert.Equal(1, updated);

            var deleted = await db.Invoices.ExecuteDeleteForTenantAsync(accessor);
            Assert.Equal(1, deleted);
        }

        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantB, "c-b", true, DateTimeOffset.UtcNow)))
        {
            using var s = sp.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();
            var remaining = await db.Invoices.AsNoTracking().SingleAsync();
            Assert.Equal("B-1", remaining.Label);
        }
    }

    [Fact]
    public async Task Cache_EnforcesEntryAndByteQuotas_AndMultiInstanceInvalidation()
    {
        var opts = Options.Create(new MultiTenantSaasCoreOptions { MetadataCacheTtl = TimeSpan.FromMinutes(10) });
        var bus = new InMemoryTenantInvalidationBus();
        var cacheNode1 = new InMemoryTenantMetadataCache(opts);
        var cacheNode2 = new InMemoryTenantMetadataCache(opts);

        await using var sp1 = new ServiceCollection().AddMultiTenantSaasCore().BuildServiceProvider();
        await using var sp2 = new ServiceCollection().AddMultiTenantSaasCore().BuildServiceProvider();
        var accessor1 = sp1.GetRequiredService<ITenantContextAccessor>();
        var scopeFactory1 = sp1.GetRequiredService<ITenantScopeFactory>();
        var accessor2 = sp2.GetRequiredService<ITenantContextAccessor>();
        var scopeFactory2 = sp2.GetRequiredService<ITenantScopeFactory>();

        using var tenantCache1 = new QuotaEnforcingTenantCache(accessor1, cacheNode1, bus, new TenantCacheOptions
        {
            DefaultMaxEntriesPerTenant = 2,
            DefaultMaxBytesPerTenant = 128
        });
        using var tenantCache2 = new QuotaEnforcingTenantCache(accessor2, cacheNode2, bus, new TenantCacheOptions
        {
            DefaultMaxEntriesPerTenant = 2,
            DefaultMaxBytesPerTenant = 128
        });

        var tenantA = MakeTenant("tenant-a");
        var tenantB = MakeTenant("tenant-b");
        cacheNode1.Store(tenantA);
        cacheNode2.Store(tenantA);

        using (scopeFactory1.BeginScope(TenantContext.FromMetadata(tenantA, "c1", true, DateTimeOffset.UtcNow)))
        {
            await tenantCache1.StoreAsync("k1", "val1");
            await tenantCache1.StoreAsync("k2", "val2");
            await Assert.ThrowsAsync<TenantCacheQuotaExceededException>(() => tenantCache1.StoreAsync("k3", "val3"));
        }

        // Tenant B is unaffected by Tenant A hitting quota.
        using (scopeFactory1.BeginScope(TenantContext.FromMetadata(tenantB, "c2", true, DateTimeOffset.UtcNow)))
        {
            await tenantCache1.StoreAsync("k1", "b-val");
            Assert.True(tenantCache1.TryGet<string>("k1", out var bVal));
            Assert.Equal("b-val", bVal);
            await Assert.ThrowsAsync<TenantCacheQuotaExceededException>(() => tenantCache1.StoreAsync("huge", new string('x', 500)));
        }

        // Multi-instance invalidation propagates from node 1 -> node 2 via bus.
        using (scopeFactory2.BeginScope(TenantContext.FromMetadata(tenantA, "c3", true, DateTimeOffset.UtcNow)))
        {
            await tenantCache2.StoreAsync("k1", "node2-val");
            Assert.True(tenantCache2.TryGet<string>("k1", out _));
        }

        bus.PublishInvalidation(tenantA.TenantId, tenantA.TenantSlug, newMetadataVersion: 2);
        Assert.False(cacheNode1.TryGetById(tenantA.TenantId, out _));
        Assert.False(cacheNode2.TryGetById(tenantA.TenantId, out _));
        Assert.Equal(0, tenantCache2.GetUsage(tenantA.TenantId).EntryCount);
    }

    [Fact]
    public async Task BackgroundJobs_RehydrateExplicitEnvelope_AndIgnoreAmbientContext()
    {
        var (_, sp) = CreateSqliteFixture();
        await using var __ = sp;

        var registry = sp.GetRequiredService<InMemoryTenantRegistry>();
        var tenantA = MakeTenant("tenant-a");
        var tenantB = MakeTenant("tenant-b");
        await registry.UpsertAsync(tenantA);
        await registry.UpsertAsync(tenantB);

        var processor = new TenantWorkItemProcessor(sp.GetRequiredService<IServiceScopeFactory>());
        var scopeFactory = sp.GetRequiredService<ITenantScopeFactory>();

        var envelope = TenantWorkItemEnvelope.Create(
            TenantContext.FromMetadata(tenantB, "corr-job-b", true, DateTimeOffset.UtcNow),
            payload: "generate-invoice",
            idempotencyKey: "job-key-1");

        var serialized = TenantWorkItemEnvelope.Serialize(envelope);
        var deserialized = TenantWorkItemEnvelope.Deserialize<string>(serialized);

        // Execute while ambient context is wrongly set to Tenant A — job MUST observe Tenant B!
        TenantId observedTenant = TenantId.Empty;
        using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenantA, "wrong-ambient", true, DateTimeOffset.UtcNow)))
        {
            var result = await processor.ProcessAsync(deserialized, (innerSp, _, _, _) =>
            {
                observedTenant = innerSp.GetRequiredService<ITenantContextAccessor>().Required.TenantId;
                return Task.CompletedTask;
            });

            Assert.True(result.Executed);
            Assert.Equal(tenantB.TenantId, observedTenant);

            // Duplicate idempotency key is safely skipped.
            var dup = await processor.ProcessAsync(deserialized, (_, _, _, _) => Task.CompletedTask);
            Assert.False(dup.Executed);
            Assert.True(dup.SkippedDuplicate);
        }
    }

    [Fact]
    public async Task Provisioning_AndConcurrentSuspend_CannotPromoteSuspendedTenantToActive()
    {
        var registry = new InMemoryTenantRegistry();
        using var lockProvider = new InMemoryTenantLockProvider();
        using var audit = new TenantAuditDispatcher(
            new NullAuditSink(),
            Options.Create(new MultiTenantSaasCoreOptions()),
            NullLogger<TenantAuditDispatcher>.Instance);

        var suspendDuringStep = new ConcurrentSuspendStep(registry);
        var orchestrator = new TenantProvisioningOrchestrator(
            registry,
            IdGen,
            lockProvider,
            [suspendDuringStep],
            audit);

        var result = await orchestrator.ProvisionAsync(
            new ProvisionTenantRequest("race-tenant", "Race Corp", IsolationMode.SharedDatabase, "pro", "idem-race-1"),
            "cp-admin");

        // Concurrent Suspend MUST win; provisioning MUST NOT overwrite Suspended back to Active.
        Assert.Equal(TenantStatus.Suspended, result.Tenant.Status);

        // Idempotent replay returns existing tenant without re-running steps.
        var replay = await orchestrator.ProvisionAsync(
            new ProvisionTenantRequest("race-tenant", "Race Corp", IsolationMode.SharedDatabase, "pro", "idem-race-1"),
            "cp-admin");
        Assert.True(replay.WasIdempotentReplay);
        Assert.Equal(result.Tenant.TenantId, replay.Tenant.TenantId);
    }

    [Fact]
    public async Task ConnectionPoolGovernor_AndSqlServerRlsGenerator_EnforceBoundaries()
    {
        using var governor = new TenantConnectionPoolGovernor(new TenantPoolGovernorOptions
        {
            GlobalMaxActiveConnections = 2,
            PerTenantMaxActiveConnections = 1,
            AcquisitionTimeout = TimeSpan.FromMilliseconds(50)
        });

        var t1 = IdGen.NewId();
        var t2 = IdGen.NewId();

        using var lease1 = await governor.AcquireAsync(t1);
        await Assert.ThrowsAsync<TimeoutException>(() => governor.AcquireAsync(t1));

        // Different tenant still gets remaining global slot.
        using var lease2 = await governor.AcquireAsync(t2);

        var rlsSql = SqlServerRlsPolicyGenerator.GenerateSecurityPolicySql("dbo", "Invoices");
        Assert.Contains("SESSION_CONTEXT(N'tenant_id')", rlsSql, StringComparison.Ordinal);
        Assert.Contains("CREATE SECURITY POLICY", rlsSql, StringComparison.Ordinal);
        Assert.Contains("BEFORE DELETE", rlsSql, StringComparison.Ordinal);

        Assert.Throws<TenantResolutionException>(() => TenantSchemaValidator.Validate("dbo; DROP TABLE Users;--"));
        Assert.Equal("t_acme_01", TenantSchemaValidator.Validate("T_Acme_01"));
    }

    [Fact]
    public void Observability_NeverEmitsTenantIdAsMetricDimension()
    {
        using var telemetry = new MultiTenantTelemetry();
        var observedTagKeys = new List<string>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == MultiTenantTelemetry.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                observedTagKeys.Add(tag.Key);
            }
        });
        listener.Start();

        telemetry.RecordRequest("enterprise", IsolationMode.DatabasePerTenant, "ok");
        telemetry.RecordIsolationViolation("identity_conflict", IsolationMode.SharedDatabase);
        telemetry.RecordProvisioningFailure(IsolationMode.SchemaPerTenant, "timeout");
        telemetry.RecordCacheQuotaRejection("starter", "bytes");

        Assert.NotEmpty(observedTagKeys);
        Assert.DoesNotContain(observedTagKeys, k => k.Contains("tenant.id", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FiftyTenantConcurrentStressTest_ZeroCrossTenantLeakage()
    {
        var (connection, sp) = CreateSqliteFixture();
        await using var _ = connection;
        await using var __ = sp;

        var tenants = Enumerable.Range(1, 50)
            .Select(i => MakeTenant($"stress-{i:D2}"))
            .ToList();

        var scopeFactory = sp.GetRequiredService<ITenantScopeFactory>();
        using var cache = new QuotaEnforcingTenantCache(
            sp.GetRequiredService<ITenantContextAccessor>(),
            sp.GetRequiredService<ITenantMetadataCache>(),
            new InMemoryTenantInvalidationBus());

        // Seed sequentially into shared SQLite in-memory connection (SQLite writes are serialized).
        foreach (var t in tenants)
        {
            using (scopeFactory.BeginScope(TenantContext.FromMetadata(t, $"seed-{t.TenantSlug}", true, DateTimeOffset.UtcNow)))
            {
                using var s = sp.CreateScope();
                var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();
                db.Invoices.Add(new TestInvoice { Id = Guid.CreateVersion7(), Label = $"SECRET-{t.TenantSlug}" });
                await db.SaveChangesAsync();
            }
        }

        // Hammer cache + nested scopes concurrently across all 50 tenants.
        await Parallel.ForEachAsync(tenants, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (tenant, ct) =>
        {
            using (scopeFactory.BeginScope(TenantContext.FromMetadata(tenant, $"run-{tenant.TenantSlug}", true, DateTimeOffset.UtcNow)))
            {
                var expected = $"SECRET-{tenant.TenantSlug}";
                var cached = await cache.GetOrCreateAsync("secret", _ => Task.FromResult(expected), cancellationToken: ct);
                Assert.Equal(expected, cached);

                await Task.Yield();
                var current = sp.GetRequiredService<ITenantContextAccessor>().Required;
                Assert.Equal(tenant.TenantId, current.TenantId);
            }
        });

        // Verify every tenant reads ONLY its own SQLite row.
        foreach (var t in tenants)
        {
            using (scopeFactory.BeginScope(TenantContext.FromMetadata(t, $"verify-{t.TenantSlug}", true, DateTimeOffset.UtcNow)))
            {
                using var s = sp.CreateScope();
                var db = s.ServiceProvider.GetRequiredService<RedTeamDbContext>();
                var rows = await db.Invoices.AsNoTracking().Select(i => i.Label).ToListAsync();
                Assert.Equal([$"SECRET-{t.TenantSlug}"], rows);
            }
        }
    }

    public sealed class TestInvoice : ITenantMutableScoped, ISoftDeletable
    {
        public Guid Id { get; set; }
        public TenantId TenantId { get; set; }
        public required string Label { get; set; }
        public bool IsDeleted { get; set; }
    }

    public sealed class RedTeamDbContext(DbContextOptions<RedTeamDbContext> options, ITenantContextAccessor tenantContextAccessor)
        : MultiTenantDbContextBase(options, tenantContextAccessor)
    {
        public DbSet<TestInvoice> Invoices => Set<TestInvoice>();
    }

    private sealed class ConcurrentSuspendStep(InMemoryTenantRegistry registry) : IProvisioningStep
    {
        public string Name => "simulate-concurrent-suspend";

        public async Task ExecuteAsync(TenantMetadata tenant, CancellationToken cancellationToken = default)
        {
            var suspended = TenantLifecycleStateMachine.Transition(tenant, TenantStatus.Suspended, tenant.MetadataVersion, DateTimeOffset.UtcNow);
            await registry.UpsertAsync(suspended, cancellationToken).ConfigureAwait(false);
        }

        public Task CompensateAsync(TenantMetadata tenant, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NullAuditSink : ITenantAuditSink
    {
        public ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
