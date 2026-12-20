using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Core.Auditing;
using MultiTenantSaas.Core.Authorization;
using MultiTenantSaas.Core.Lifecycle;
using MultiTenantSaas.Core.Metadata;
using MultiTenantSaas.Core.Options;
using MultiTenantSaas.Core.Primitives;

namespace MultiTenantSaas.UnitTests;

public sealed class LifecycleMetadataAndAuditingTests
{
    private static readonly UuidV7TenantIdGenerator IdGen = new();

    private static TenantMetadata MakeTenant(TenantStatus status = TenantStatus.Pending, long version = 1) =>
        new(
            IdGen.NewId(),
            TenantSlug.Parse("acme-tenant", CultureInfo.InvariantCulture),
            "Acme",
            status,
            IsolationMode.SharedDatabase,
            "starter",
            version,
            new TenantStorageDescriptor(IsolationMode.SharedDatabase),
            DateTimeOffset.UtcNow);

    [Fact]
    public void Lifecycle_AllowsValidTransitions_AndRejectsIllegalOrStaleTransitions()
    {
        var pending = MakeTenant(TenantStatus.Pending, 1);
        var provisioning = TenantLifecycleStateMachine.Transition(pending, TenantStatus.Provisioning, 1, DateTimeOffset.UtcNow);
        Assert.Equal(TenantStatus.Provisioning, provisioning.Status);
        Assert.Equal(2, provisioning.MetadataVersion);

        // Simulate concurrent Suspend winning version 2 -> Provisioning completing with stale expectedVersion 2 fails.
        var suspended = TenantLifecycleStateMachine.Transition(provisioning, TenantStatus.Suspended, 2, DateTimeOffset.UtcNow);
        Assert.Equal(TenantStatus.Suspended, suspended.Status);
        Assert.Equal(3, suspended.MetadataVersion);

        Assert.Throws<TenantStateTransitionException>(() =>
            TenantLifecycleStateMachine.Transition(suspended, TenantStatus.Active, expectedVersion: 2, DateTimeOffset.UtcNow));

        // Archived is terminal.
        var offboarding = TenantLifecycleStateMachine.Transition(suspended, TenantStatus.Offboarding, 3, DateTimeOffset.UtcNow);
        var archived = TenantLifecycleStateMachine.Transition(offboarding, TenantStatus.Archived, 4, DateTimeOffset.UtcNow);
        Assert.Throws<TenantStateTransitionException>(() =>
            TenantLifecycleStateMachine.Transition(archived, TenantStatus.Active, 5, DateTimeOffset.UtcNow));

        // Verify frozen matrix restrictions (ADR-006).
        Assert.False(TenantLifecyclePolicy.CanTransition(TenantStatus.Pending, TenantStatus.Suspended));
        Assert.False(TenantLifecyclePolicy.CanTransition(TenantStatus.Suspended, TenantStatus.Failed));
        Assert.True(TenantLifecyclePolicy.CanTransition(TenantStatus.Offboarding, TenantStatus.Failed));
        Assert.True(TenantLifecyclePolicy.CanTransition(TenantStatus.Failed, TenantStatus.Pending));
        Assert.Empty(TenantLifecyclePolicy.GetAllowedTransitions(TenantStatus.Archived));
    }

    [Fact]
    public void MetadataCache_NeverOverwritesNewerVersion_AndRespectsInvalidation()
    {
        var cache = new InMemoryTenantMetadataCache(Options.Create(new MultiTenantSaasCoreOptions
        {
            MetadataCacheTtl = TimeSpan.FromMinutes(5)
        }));

        var v2 = MakeTenant(TenantStatus.Suspended, version: 2);
        var staleV1 = v2 with { Status = TenantStatus.Active, MetadataVersion = 1 };

        cache.Store(v2);
        cache.Store(staleV1);

        Assert.True(cache.TryGetById(v2.TenantId, out var cached));
        Assert.Equal(2, cached!.MetadataVersion);
        Assert.Equal(TenantStatus.Suspended, cached.Status);

        cache.Invalidate(v2.TenantId, v2.TenantSlug);
        Assert.False(cache.TryGetById(v2.TenantId, out _));
        Assert.False(cache.TryGetBySlug(v2.TenantSlug, out _));
    }

    [Fact]
    public async Task AuditDispatcher_ChainsHashes_AndEnforcesFailClosedPolicy()
    {
        var recorded = new List<TenantAuditEvent>();
        var sink = new RecordingSink(recorded);
        var dispatcher = new TenantAuditDispatcher(
            sink,
            Options.Create(new MultiTenantSaasCoreOptions { AuditFailurePolicy = AuditFailurePolicy.FailClosed }),
            NullLogger<TenantAuditDispatcher>.Instance);

        var e1 = new TenantAuditEvent(Guid.CreateVersion7(), "test.1", DateTimeOffset.UtcNow, null, "u1", "c1", "Ok", "r1");
        var e2 = new TenantAuditEvent(Guid.CreateVersion7(), "test.2", DateTimeOffset.UtcNow, null, "u1", "c1", "Ok", "r2");

        await dispatcher.DispatchAsync(e1);
        await dispatcher.DispatchAsync(e2);

        Assert.Equal("GENESIS", recorded[0].PreviousEventHash);
        Assert.NotNull(recorded[0].EventHash);
        Assert.Equal(recorded[0].EventHash, recorded[1].PreviousEventHash);

        var failingDispatcher = new TenantAuditDispatcher(
            new FailingSink(),
            Options.Create(new MultiTenantSaasCoreOptions { AuditFailurePolicy = AuditFailurePolicy.FailClosed }),
            NullLogger<TenantAuditDispatcher>.Instance);

        await Assert.ThrowsAsync<TenantAuditPersistenceException>(() => failingDispatcher.DispatchAsync(e1).AsTask());
    }

    [Fact]
    public async Task AuditDispatcher_BufferAndAlert_RetainsEventOnSinkFailure()
    {
        var dispatcher = new TenantAuditDispatcher(
            new FailingSink(),
            Options.Create(new MultiTenantSaasCoreOptions { AuditFailurePolicy = AuditFailurePolicy.BufferAndAlert }),
            NullLogger<TenantAuditDispatcher>.Instance);

        var e1 = new TenantAuditEvent(Guid.CreateVersion7(), "test.buf", DateTimeOffset.UtcNow, null, "u1", "c1", "Ok", "r1");
        await dispatcher.DispatchAsync(e1);

        Assert.Equal(1, dispatcher.BufferedCount);
    }

    [Fact]
    public async Task BypassAuthorization_RejectsNonAdmin_AndAuditsValidGrant()
    {
        var recorded = new List<TenantAuditEvent>();
        var dispatcher = new TenantAuditDispatcher(
            new RecordingSink(recorded),
            Options.Create(new MultiTenantSaasCoreOptions()),
            NullLogger<TenantAuditDispatcher>.Instance);

        var service = new DefaultBypassAuthorizationService(
            Options.Create(new MultiTenantSaasCoreOptions { MaxBypassDuration = TimeSpan.FromMinutes(15) }),
            dispatcher);

        var nonAdmin = new TenantPrincipalContext(true, "user-1", false, new HashSet<TenantId>(), ["member"]);
        await Assert.ThrowsAsync<TenantBypassDeniedException>(() =>
            service.AuthorizeBypassAsync(nonAdmin, "debug", null, TimeSpan.FromMinutes(5)).AsTask());

        var admin = new TenantPrincipalContext(true, "admin-1", true, new HashSet<TenantId>(), ["platform-admin"]);
        var grant = await service.AuthorizeBypassAsync(admin, "Support ticket #901", null, TimeSpan.FromMinutes(10));

        Assert.Equal("admin-1", grant.ActorId);
        Assert.Single(recorded);
        Assert.Equal("tenant.bypass.granted", recorded[0].EventType);
    }

    private sealed class RecordingSink(List<TenantAuditEvent> items) : ITenantAuditSink
    {
        public ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            items.Add(auditEvent);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingSink : ITenantAuditSink
    {
        public ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("Audit store unavailable"));
    }
}
