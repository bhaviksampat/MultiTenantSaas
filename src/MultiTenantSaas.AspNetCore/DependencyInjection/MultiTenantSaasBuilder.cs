using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Resolution;
using MultiTenantSaas.AspNetCore.Auditing;
using MultiTenantSaas.AspNetCore.Authorization;
using MultiTenantSaas.AspNetCore.Middleware;
using MultiTenantSaas.AspNetCore.Options;
using MultiTenantSaas.AspNetCore.RateLimiting;
using MultiTenantSaas.AspNetCore.Resolution;
using MultiTenantSaas.Core;

namespace MultiTenantSaas.AspNetCore;

/// <summary>
/// Fluent builder for configuring MultiTenantSaas in ASP.NET Core hosts with explicit trust policies.
/// </summary>
public sealed class MultiTenantSaasBuilder
{
    internal MultiTenantSaasBuilder(IServiceCollection services)
    {
        Services = services;
    }

    public IServiceCollection Services { get; }

    public MultiTenantSaasBuilder WithResolution(Action<TenantResolutionBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new TenantResolutionBuilder(Services);
        configure(builder);
        return this;
    }

    public MultiTenantSaasBuilder WithAuthorization<TAuthorizationService>()
        where TAuthorizationService : class, ITenantAuthorizationService
    {
        Services.Replace(ServiceDescriptor.Scoped<ITenantAuthorizationService, TAuthorizationService>());
        return this;
    }

    public MultiTenantSaasBuilder WithPrincipalFactory<TPrincipalFactory>()
        where TPrincipalFactory : class, ITenantPrincipalFactory
    {
        Services.Replace(ServiceDescriptor.Scoped<ITenantPrincipalFactory, TPrincipalFactory>());
        return this;
    }

    public MultiTenantSaasBuilder WithAuditSink<TAuditSink>()
        where TAuditSink : class, ITenantAuditSink
    {
        Services.Replace(ServiceDescriptor.Singleton<ITenantAuditSink, TAuditSink>());
        return this;
    }

    public MultiTenantSaasBuilder WithTenantRateLimiting(Action<TenantRateLimitingOptions>? configure = null)
    {
        Services.AddMultiTenantRateLimiting(configure);
        return this;
    }
}

/// <summary>
/// Fluent builder registering ordered tenant identity candidate extractors with explicit trust levels.
/// </summary>
public sealed class TenantResolutionBuilder
{
    private readonly IServiceCollection _services;

    internal TenantResolutionBuilder(IServiceCollection services)
    {
        _services = services;
    }

    public TenantResolutionBuilder FromJwtClaim(string claimType = "tid")
    {
        _services.AddScoped<ITenantCandidateSource>(sp =>
            new JwtClaimTenantCandidateSource(sp.GetRequiredService<IHttpContextAccessor>(), claimType));
        return this;
    }

    public TenantResolutionBuilder FromApiKey<TResolver>(string headerName = "X-Api-Key")
        where TResolver : class, IApiKeyTenantResolver
    {
        _services.TryAddScoped<IApiKeyTenantResolver, TResolver>();
        _services.AddScoped<ITenantCandidateSource>(sp =>
            new ApiKeyTenantCandidateSource(
                sp.GetRequiredService<IHttpContextAccessor>(),
                sp.GetRequiredService<IApiKeyTenantResolver>(),
                headerName));
        return this;
    }

    public TenantResolutionBuilder FromHeader(string headerName = "X-Tenant-Id")
    {
        _services.AddScoped<ITenantCandidateSource>(sp =>
            new HeaderTenantCandidateSource(sp.GetRequiredService<IHttpContextAccessor>(), headerName));
        return this;
    }

    public TenantResolutionBuilder FromRoute(string parameterName = "tenant")
    {
        _services.AddScoped<ITenantCandidateSource>(sp =>
            new RouteTenantCandidateSource(sp.GetRequiredService<IHttpContextAccessor>(), parameterName));
        return this;
    }

    public TenantResolutionBuilder FromSubdomain(string? baseDomain = null)
    {
        _services.AddScoped<ITenantCandidateSource>(sp =>
            new SubdomainTenantCandidateSource(sp.GetRequiredService<IHttpContextAccessor>(), baseDomain));
        return this;
    }
}

/// <summary>
/// Service registration and middleware pipeline entry points for MultiTenantSaas.AspNetCore.
/// </summary>
public static class MultiTenantSaasAspNetCoreExtensions
{
    public static MultiTenantSaasBuilder AddMultiTenantSaas(
        this IServiceCollection services,
        Action<MultiTenantSaasAspNetCoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var aspNetOptions = new MultiTenantSaasAspNetCoreOptions();
        configure?.Invoke(aspNetOptions);

        services.AddOptions<MultiTenantSaasAspNetCoreOptions>()
            .Configure(opt =>
            {
                opt.CorrelationIdHeader = aspNetOptions.CorrelationIdHeader;
                opt.SubjectClaimType = aspNetOptions.SubjectClaimType;
                opt.TenantMembershipClaimType = aspNetOptions.TenantMembershipClaimType;
                opt.PlatformAdminRole = aspNetOptions.PlatformAdminRole;
                opt.AuditSecurityRejections = aspNetOptions.AuditSecurityRejections;
                opt.ConfigureCore = aspNetOptions.ConfigureCore;
            });

        services.AddHttpContextAccessor();
        services.AddMultiTenantSaasCore(aspNetOptions.ConfigureCore);

        services.TryAddSingleton<ITenantAuditSink, LoggingTenantAuditSink>();
        services.TryAddScoped<ITenantPrincipalFactory, ClaimsTenantPrincipalFactory>();

        return new MultiTenantSaasBuilder(services);
    }

    /// <summary>
    /// Adds the enforced 8-step <see cref="TenantResolutionMiddleware"/>.
    /// Fails fast at startup if authentication services are not registered.
    /// MUST be placed AFTER <c>app.UseRouting()</c> and <c>app.UseAuthentication()</c>,
    /// and BEFORE <c>app.UseRateLimiter()</c> / endpoint execution.
    /// </summary>
    public static IApplicationBuilder UseMultiTenantSaas(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var authSchemeProvider = app.ApplicationServices.GetService<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>();
        if (authSchemeProvider is null)
        {
            throw new InvalidOperationException(
                "Authentication services are not registered. Call builder.Services.AddAuthentication() and app.UseAuthentication() " +
                "before app.UseMultiTenantSaas() to satisfy the mandatory ADR-001 8-step pipeline order.");
        }

        return app.UseMiddleware<TenantResolutionMiddleware>();
    }
}
