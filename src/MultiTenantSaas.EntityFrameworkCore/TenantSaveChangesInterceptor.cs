using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.EntityFrameworkCore;

/// <summary>
/// Enforces tenant stamping on insert and blocks cross-tenant tracked or detached entity mutations.
/// Note: Does NOT intercept <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> or raw SQL — use <see cref="TenantBulkOperations"/>
/// and database-level RLS (SQL Server <see cref="SqlServerRlsPolicyGenerator"/>) per ADR-003.
/// </summary>
public sealed class TenantSaveChangesInterceptor : SaveChangesInterceptor
{
    private readonly ITenantContextAccessor _tenantContextAccessor;

    public TenantSaveChangesInterceptor(ITenantContextAccessor tenantContextAccessor)
    {
        ArgumentNullException.ThrowIfNull(tenantContextAccessor);
        _tenantContextAccessor = tenantContextAccessor;
    }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is not null)
        {
            EnforceTenantBoundaries(eventData.Context);
        }

        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is not null)
        {
            EnforceTenantBoundaries(eventData.Context);
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private void EnforceTenantBoundaries(DbContext context)
    {
        if (context is ITenantFilteredDbContext filteredContext)
        {
            filteredContext.EnsureTenantBindingUnchanged();
        }

        var scopedEntries = context.ChangeTracker.Entries<ITenantScoped>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList();

        if (scopedEntries.Count == 0)
        {
            return;
        }

        var current = _tenantContextAccessor.Current;
        if (current is null)
        {
            throw new TenantContextMissingException(
                "Attempted to persist tenant-scoped entities without an established ITenantContext.");
        }

        if (current.IsBypassActive)
        {
            var grant = current.BypassGrant ?? throw new TenantBypassDeniedException("bypass.missing_grant", "Active bypass flag without grant.");
            foreach (var entry in scopedEntries)
            {
                if (!grant.Permits(entry.Entity.TenantId))
                {
                    throw new TenantBypassDeniedException(
                        "bypass.target_denied",
                        $"Bypass grant '{grant.GrantId}' does not permit modifying tenant '{entry.Entity.TenantId}'.");
                }
            }

            return;
        }

        var activeTenantId = current.TenantId;
        if (activeTenantId.IsEmpty)
        {
            throw new TenantContextMissingException("Active tenant context contains an empty TenantId.");
        }

        if (!TenantLifecyclePolicy.AllowsWrites(current.Status))
        {
            throw new TenantAuthorizationException(
                "tenant.write_disallowed",
                $"Writes are forbidden while tenant '{activeTenantId}' is in status '{current.Status}'.");
        }

        foreach (var entry in scopedEntries)
        {
            ValidateEntry(entry, activeTenantId);
        }
    }

    private static void ValidateEntry(EntityEntry<ITenantScoped> entry, TenantId activeTenantId)
    {
        var currentProp = entry.Property(nameof(ITenantScoped.TenantId));

        if (entry.State == EntityState.Added)
        {
            if (entry.Entity.TenantId.IsEmpty)
            {
                if (entry.Entity is ITenantMutableScoped mutable)
                {
                    mutable.TenantId = activeTenantId;
                    currentProp.CurrentValue = activeTenantId;
                }
                else
                {
                    throw new TenantAuthorizationException(
                        "tenant.missing_entity_tenant_id",
                        $"Entity '{entry.Metadata.ClrType.Name}' has an empty TenantId and does not implement ITenantMutableScoped.",
                        isSecurityViolation: true);
                }
            }
            else if (entry.Entity.TenantId != activeTenantId)
            {
                throw new TenantAuthorizationException(
                    "tenant.cross_tenant_insert",
                    $"Blocked insert of '{entry.Metadata.ClrType.Name}' targeting tenant '{entry.Entity.TenantId}' while active tenant is '{activeTenantId}'.",
                    isSecurityViolation: true);
            }

            return;
        }

        // Modified or Deleted (covers tracked AND detached-then-attached crafted entities!)
        var originalTenant = (TenantId)currentProp.OriginalValue!;
        var targetTenant = (TenantId)currentProp.CurrentValue!;

        if (originalTenant != activeTenantId || targetTenant != activeTenantId)
        {
            throw new TenantAuthorizationException(
                "tenant.cross_tenant_mutation",
                $"Blocked cross-tenant {entry.State} on '{entry.Metadata.ClrType.Name}'. Original='{originalTenant}', Target='{targetTenant}', Active='{activeTenantId}'.",
                isSecurityViolation: true);
        }
    }
}
