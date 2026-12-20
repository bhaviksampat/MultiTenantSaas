using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.EntityFrameworkCore;

/// <summary>
/// Standardized EF Core 10 Named Query Filter keys separating tenant isolation from soft delete (ADR-003).
/// Disabling <see cref="SoftDeleteFilter"/> never disables <see cref="TenantFilter"/>.
/// </summary>
public static class TenantQueryFilterNames
{
    public const string TenantFilter = "TenantFilter";
    public const string SoftDeleteFilter = "SoftDeleteFilter";
}

/// <summary>
/// Converts strongly typed <see cref="TenantId"/> to/from database <see cref="Guid"/> values.
/// </summary>
public sealed class TenantIdValueConverter : ValueConverter<TenantId, Guid>
{
    public TenantIdValueConverter()
        : base(id => id.Value, guid => new TenantId(guid))
    {
    }
}

/// <summary>
/// Nullable variant of <see cref="TenantIdValueConverter"/> for parameterized query filter evaluation.
/// </summary>
public sealed class NullableTenantIdValueConverter : ValueConverter<TenantId?, Guid?>
{
    public NullableTenantIdValueConverter()
        : base(
            id => id.HasValue ? id.Value.Value : null,
            guid => guid.HasValue ? new TenantId(guid.Value) : null)
    {
    }
}

/// <summary>
/// Implemented by any domain <see cref="Microsoft.EntityFrameworkCore.DbContext"/> (no forced base class required)
/// to supply dynamic per-request tenant filter values to EF Core 10 Named Query Filters.
/// </summary>
public interface ITenantFilteredDbContext
{
    TenantId CurrentTenantIdOrEmpty { get; }
    bool HasActiveTenant { get; }
    bool IsTenantBypassActive { get; }
    string? CurrentSchema { get; }

    /// <summary>
    /// Verifies that the ambient tenant context has not changed since this <c>DbContext</c>
    /// bound its tenant identity. Prevents tenant-switching and stale context-pool reuse.
    /// </summary>
    void EnsureTenantBindingUnchanged();
}
