namespace MultiTenantSaas.Abstractions.Primitives;

/// <summary>
/// Abstraction over tenant identifier generation (allows UUIDv7 or deterministic test generators).
/// </summary>
public interface ITenantIdGenerator
{
    TenantId NewId();
}

/// <summary>
/// Storage isolation strategy applied to a tenant.
/// </summary>
public enum IsolationMode
{
    SharedDatabase = 0,
    SchemaPerTenant = 1,
    DatabasePerTenant = 2
}

/// <summary>
/// Eight-state tenant lifecycle model per ADR-006.
/// </summary>
public enum TenantStatus
{
    Pending = 0,
    Provisioning = 1,
    Active = 2,
    Suspended = 3,
    ReadOnly = 4,
    Offboarding = 5,
    Archived = 6,
    Failed = 7
}

/// <summary>
/// Marker interface explicitly declaring that a domain entity belongs to a single tenant.
/// </summary>
public interface ITenantScoped
{
    TenantId TenantId { get; }
}

/// <summary>
/// Extended marker allowing the framework's persistence layer to stamp <see cref="ITenantScoped.TenantId"/> on insert.
/// </summary>
public interface ITenantMutableScoped : ITenantScoped
{
    new TenantId TenantId { get; set; }
}

/// <summary>
/// Marker interface for soft-deletable entities, governed by a separate EF Core named filter from TenantFilter.
/// </summary>
public interface ISoftDeletable
{
    bool IsDeleted { get; set; }
}
