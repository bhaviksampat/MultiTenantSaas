using System.Globalization;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Core.Context;
using MultiTenantSaas.Core.Primitives;

namespace MultiTenantSaas.UnitTests;

public sealed class TenantContextScopeTests
{
    private static TenantMetadata CreateMetadata(string slug, TenantStatus status = TenantStatus.Active)
    {
        var id = new UuidV7TenantIdGenerator().NewId();
        return new TenantMetadata(
            id,
            TenantSlug.Parse(slug, CultureInfo.InvariantCulture),
            slug,
            status,
            IsolationMode.SharedDatabase,
            "starter",
            1,
            new TenantStorageDescriptor(IsolationMode.SharedDatabase),
            DateTimeOffset.UtcNow);
    }

    [Fact]
    public void Required_FailsClosed_WhenNoContextEstablished()
    {
        var manager = new TenantContextScopeManager();
        Assert.Null(manager.Current);
        Assert.Throws<TenantContextMissingException>(() => _ = manager.Required);
    }

    [Fact]
    public void NestedScopes_RestorePriorContext_InLifoOrder()
    {
        var manager = new TenantContextScopeManager();
        var tenantA = TenantContext.FromMetadata(CreateMetadata("tenant-a"), "corr-a", true, DateTimeOffset.UtcNow);
        var tenantB = TenantContext.FromMetadata(CreateMetadata("tenant-b"), "corr-b", true, DateTimeOffset.UtcNow);

        using (manager.BeginScope(tenantA))
        {
            Assert.Equal(tenantA.TenantId, manager.Required.TenantId);

            using (manager.BeginScope(tenantB))
            {
                Assert.Equal(tenantB.TenantId, manager.Required.TenantId);
            }

            Assert.Equal(tenantA.TenantId, manager.Required.TenantId);
        }

        Assert.Null(manager.Current);
    }

    [Fact]
    public void OutOfOrderDisposal_ThrowsInvalidOperationException()
    {
        var manager = new TenantContextScopeManager();
        var tenantA = TenantContext.FromMetadata(CreateMetadata("tenant-a"), "corr-a", true, DateTimeOffset.UtcNow);
        var tenantB = TenantContext.FromMetadata(CreateMetadata("tenant-b"), "corr-b", true, DateTimeOffset.UtcNow);

        var outer = manager.BeginScope(tenantA);
        var inner = manager.BeginScope(tenantB);

        Assert.Throws<InvalidOperationException>(() => outer.Dispose());

        // Cleanup inner cleanly so AsyncLocal does not leak into other tests.
        inner.Dispose();
        Assert.Equal(tenantA.TenantId, manager.Current?.TenantId);
    }

    [Fact]
    public void DoubleDispose_IsIdempotent()
    {
        var manager = new TenantContextScopeManager();
        var tenantA = TenantContext.FromMetadata(CreateMetadata("tenant-a"), "corr-a", true, DateTimeOffset.UtcNow);

        var scope = manager.BeginScope(tenantA);
        scope.Dispose();
        scope.Dispose();

        Assert.Null(manager.Current);
    }

    [Fact]
    public async Task SuppressedScope_AndSuppressedFlow_PreventLeakage()
    {
        var manager = new TenantContextScopeManager();
        var tenantA = TenantContext.FromMetadata(CreateMetadata("tenant-a"), "corr-a", true, DateTimeOffset.UtcNow);

        using (manager.BeginScope(tenantA))
        {
            using (manager.BeginSuppressedScope())
            {
                Assert.Null(manager.Current);
                await Task.Yield();
                Assert.Null(manager.Current);
            }

            Assert.Equal(tenantA.TenantId, manager.Required.TenantId);

            Task<TenantId?>? fireAndForgetTask = null;
            TenantContextScopeManager.RunWithSuppressedFlow(() =>
            {
                fireAndForgetTask = Task.Run(() => manager.Current?.TenantId);
            });

            var observed = await fireAndForgetTask!;
            Assert.Null(observed);
        }
    }

    [Fact]
    public void BypassScope_RejectsExpiredGrant()
    {
        var manager = new TenantContextScopeManager();
        var expired = new BypassGrant(
            Guid.CreateVersion7(),
            "admin-1",
            "Investigating incident #42",
            DateTimeOffset.UtcNow.AddMinutes(-10),
            DateTimeOffset.UtcNow.AddMinutes(-1));

        Assert.Throws<TenantBypassDeniedException>(() => manager.BeginBypassScope(expired));
    }
}
