using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Abstractions.Resolution;
using MultiTenantSaas.Core.Auditing;
using MultiTenantSaas.Core.Authorization;
using MultiTenantSaas.Core.Context;
using MultiTenantSaas.Core.Metadata;
using MultiTenantSaas.Core.Options;
using MultiTenantSaas.Core.Primitives;
using MultiTenantSaas.Core.Resolution;

namespace MultiTenantSaas.Core;

/// <summary>
/// DI registration entry point for the core MultiTenantSaas runtime engine.
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMultiTenantSaasCore(
        this IServiceCollection services,
        Action<MultiTenantSaasCoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var optionsBuilder = services.AddOptions<MultiTenantSaasCoreOptions>();
        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ITenantIdGenerator, UuidV7TenantIdGenerator>();

        // Single instance exposes read-only accessor & scope factory while keeping mutation internal.
        services.TryAddSingleton<TenantContextScopeManager>();
        services.TryAddSingleton<ITenantContextAccessor>(sp => sp.GetRequiredService<TenantContextScopeManager>());
        services.TryAddSingleton<ITenantScopeFactory>(sp => sp.GetRequiredService<TenantContextScopeManager>());

        services.TryAddScoped<ITenantResolver, CompositeTenantResolver>();
        services.TryAddScoped<ITenantAuthorizationService, DefaultTenantAuthorizationService>();
        services.TryAddScoped<IBypassAuthorizationService, DefaultBypassAuthorizationService>();

        services.TryAddSingleton<ITenantMetadataCache, InMemoryTenantMetadataCache>();
        services.TryAddSingleton<ITenantAuditDispatcher, TenantAuditDispatcher>();

        return services;
    }
}
