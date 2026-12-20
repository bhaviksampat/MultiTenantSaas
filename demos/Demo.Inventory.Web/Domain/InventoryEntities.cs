using MultiTenantSaas.Abstractions.Primitives;

namespace Demo.Inventory.Web.Domain;

/// <summary>Ordinary warehouse entity — zero knowledge of MultiTenantSaas internals.</summary>
public sealed class Warehouse : ITenantMutableScoped, ISoftDeletable
{
    public Guid Id { get; set; }
    public TenantId TenantId { get; set; }
    public required string Code { get; set; }
    public required string Location { get; set; }
    public bool IsDeleted { get; set; }
}

/// <summary>Ordinary product entity — isolated by NuGet Named Query Filters &amp; SaveChangesInterceptor.</summary>
public sealed class Product : ITenantMutableScoped, ISoftDeletable
{
    public Guid Id { get; set; }
    public TenantId TenantId { get; set; }
    public Guid WarehouseId { get; set; }
    public required string Sku { get; set; }
    public required string Name { get; set; }
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public bool IsDeleted { get; set; }
}

/// <summary>Immutable stock movement ledger entry.</summary>
public sealed class StockMovement : ITenantMutableScoped
{
    public Guid Id { get; set; }
    public TenantId TenantId { get; set; }
    public Guid ProductId { get; set; }
    public int Delta { get; set; }
    public required string Reason { get; set; }
    public DateTimeOffset OccurredAtUtc { get; set; }
}

/// <summary>
/// Restock order carrying its own UNIQUE (TenantId, IdempotencyKey) constraint so even a worker crash
/// between updating business data and marking a durable job Executed cannot double-restock!
/// </summary>
public sealed class RestockOrder : ITenantMutableScoped
{
    public Guid Id { get; set; }
    public TenantId TenantId { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string Sku { get; set; }
    public int QuantityAdded { get; set; }
    public DateTimeOffset ProcessedAtUtc { get; set; }
}
