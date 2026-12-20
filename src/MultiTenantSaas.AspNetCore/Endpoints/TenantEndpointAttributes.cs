using Microsoft.AspNetCore.Builder;

namespace MultiTenantSaas.AspNetCore.Endpoints;

/// <summary>
/// Explicitly marks an endpoint as global (non-tenant-scoped), such as health checks or platform status.
/// Tenant resolution is skipped and <c>ITenantContext</c> remains null (ADR-001).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class GlobalEndpointAttribute : Attribute;

/// <summary>
/// Explicitly permits hint-only tenant resolution (subdomain, route, header) on an unauthenticated endpoint.
/// Requires an explicit endpoint policy (default: <c>public-readonly</c>); never grants access to
/// authenticated tenant-scoped endpoints or mutating operations (ADR-001).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class AllowHintTenantResolutionAttribute(string policy = "public-readonly") : Attribute
{
    public string Policy { get; } = policy;
}

/// <summary>
/// Minimal API metadata helpers for explicit tenant security declarations.
/// </summary>
public static class TenantEndpointConventionExtensions
{
    public static TBuilder AsGlobalEndpoint<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new GlobalEndpointAttribute());
    }

    public static TBuilder AllowHintTenantResolution<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new AllowHintTenantResolutionAttribute());
    }
}
