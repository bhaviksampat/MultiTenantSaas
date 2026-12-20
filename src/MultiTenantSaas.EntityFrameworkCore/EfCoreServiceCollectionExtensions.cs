using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;

namespace MultiTenantSaas.EntityFrameworkCore;

/// <summary>
/// DI and <see cref="DbContextOptionsBuilder"/> helpers for plug-and-play EF Core 10 multi-tenancy.
/// </summary>
public static class EfCoreServiceCollectionExtensions
{
    public static IServiceCollection AddMultiTenantEfCore(
        this IServiceCollection services,
        Action<TenantModelCacheOptions>? configureModelCache = null,
        Action<TenantPoolGovernorOptions>? configurePools = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var modelOptions = new TenantModelCacheOptions();
        configureModelCache?.Invoke(modelOptions);
        services.TryAddSingleton(modelOptions);

        var poolOptions = new TenantPoolGovernorOptions();
        configurePools?.Invoke(poolOptions);
        services.TryAddSingleton(poolOptions);

        services.TryAddSingleton<ControlledTenantModelCacheKeyFactory>();
        services.TryAddSingleton<TenantConnectionPoolGovernor>();
        services.TryAddScoped<TenantSaveChangesInterceptor>();
        services.TryAddScoped<SqlServerSessionContextInterceptor>();
        services.TryAddScoped<ITenantStorageProvider, DefaultTenantStorageProvider>();

        return services;
    }

    public static DbContextOptionsBuilder UseMultiTenantSaas(
        this DbContextOptionsBuilder optionsBuilder,
        IServiceProvider serviceProvider,
        bool enableSqlServerSessionContextRls = false)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var saveInterceptor = serviceProvider.GetService<TenantSaveChangesInterceptor>()
            ?? new TenantSaveChangesInterceptor(serviceProvider.GetRequiredService<ITenantContextAccessor>());
        optionsBuilder.AddInterceptors(saveInterceptor);

        var cacheKeyFactory = serviceProvider.GetService<ControlledTenantModelCacheKeyFactory>();
        if (cacheKeyFactory is not null)
        {
            optionsBuilder.ReplaceService<IModelCacheKeyFactory, ControlledTenantModelCacheKeyFactory>();
        }

        if (enableSqlServerSessionContextRls)
        {
            var rlsInterceptor = serviceProvider.GetService<SqlServerSessionContextInterceptor>()
                ?? new SqlServerSessionContextInterceptor(serviceProvider.GetRequiredService<ITenantContextAccessor>());
            optionsBuilder.AddInterceptors(rlsInterceptor);
        }

        return optionsBuilder;
    }
}
