using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.EntityFrameworkCore;

/// <summary>
/// Explicit tenant-scoped bulk operation wrappers for EF Core 10 <c>ExecuteUpdateAsync</c> / <c>ExecuteDeleteAsync</c>.
/// Because EF Core bulk operations bypass <c>SaveChangesInterceptor</c>, callers must use these helpers
/// (alongside DB RLS where supported) so tenant predicates are always enforced explicitly (ADR-003).
/// </summary>
public static class TenantBulkOperations
{
    public static Task<int> ExecuteDeleteForTenantAsync<TEntity>(
        this IQueryable<TEntity> query,
        ITenantContextAccessor tenantContextAccessor,
        CancellationToken cancellationToken = default)
        where TEntity : class, ITenantScoped
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(tenantContextAccessor);

        var tenant = RequireWritableTenant(tenantContextAccessor);
        return query
            .Where(e => e.TenantId == tenant.TenantId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public static Task<int> ExecuteUpdateForTenantAsync<TEntity>(
        this IQueryable<TEntity> query,
        ITenantContextAccessor tenantContextAccessor,
        Action<UpdateSettersBuilder<TEntity>> setPropertyCalls,
        CancellationToken cancellationToken = default)
        where TEntity : class, ITenantScoped
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(tenantContextAccessor);
        ArgumentNullException.ThrowIfNull(setPropertyCalls);

        var tenant = RequireWritableTenant(tenantContextAccessor);
        return query
            .Where(e => e.TenantId == tenant.TenantId)
            .ExecuteUpdateAsync(setPropertyCalls, cancellationToken);
    }

    private static ITenantContext RequireWritableTenant(ITenantContextAccessor accessor)
    {
        var current = accessor.Required;
        if (current.IsBypassActive)
        {
            throw new TenantBypassDeniedException(
                "bypass.bulk_forbidden",
                "Bulk tenant operations require a single explicit tenant context, not a cross-tenant bypass scope.");
        }

        if (!TenantLifecyclePolicy.AllowsWrites(current.Status))
        {
            throw new TenantAuthorizationException(
                "tenant.write_disallowed",
                $"Bulk write forbidden while tenant '{current.TenantId}' is in status '{current.Status}'.");
        }

        return current;
    }
}
