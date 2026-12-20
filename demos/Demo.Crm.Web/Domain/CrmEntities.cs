using MultiTenantSaas.Abstractions.Primitives;

namespace Demo.Crm.Web.Domain;

/// <summary>
/// Ordinary CRM Account entity — zero knowledge of MultiTenantSaas internals.
/// </summary>
public sealed class Account : ITenantMutableScoped, ISoftDeletable
{
    public Guid Id { get; set; }
    public TenantId TenantId { get; set; }
    public required string Name { get; set; }
    public required string Industry { get; set; }
    public decimal AnnualRevenue { get; set; }
    public string Status { get; set; } = "Active";
    public bool IsDeleted { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

/// <summary>
/// Ordinary CRM Deal entity — zero knowledge of MultiTenantSaas internals.
/// </summary>
public sealed class Deal : ITenantMutableScoped, ISoftDeletable
{
    public Guid Id { get; set; }
    public TenantId TenantId { get; set; }
    public Guid AccountId { get; set; }
    public required string Title { get; set; }
    public decimal Amount { get; set; }
    public string Stage { get; set; } = "Qualification";
    public bool IsDeleted { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}
