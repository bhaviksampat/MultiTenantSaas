using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Core.Primitives;

/// <summary>
/// Generates sortable UUIDv7-backed <see cref="TenantId"/> values via .NET's built-in <see cref="Guid.CreateVersion7()"/>.
/// </summary>
public sealed class UuidV7TenantIdGenerator : ITenantIdGenerator
{
    public TenantId NewId() => new(Guid.CreateVersion7());
}
