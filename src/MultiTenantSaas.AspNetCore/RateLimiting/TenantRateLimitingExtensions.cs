using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.AspNetCore.ProblemDetails;

namespace MultiTenantSaas.AspNetCore.RateLimiting;

/// <summary>
/// Options for layered, instance-local tenant rate and concurrency limiting (ADR-005).
/// Distributed quota enforcement across multiple nodes is configured via Phase 5 infrastructure.
/// </summary>
public sealed class TenantRateLimitingOptions
{
    public const string DefaultPolicyName = "MultiTenantSaas.Layered";

    public int DefaultTenantPermitLimit { get; set; } = 120;
    public TimeSpan TenantWindow { get; set; } = TimeSpan.FromMinutes(1);
    public int DefaultTenantConcurrencyLimit { get; set; } = 32;

    public int PerUserPermitLimit { get; set; } = 60;
    public TimeSpan UserWindow { get; set; } = TimeSpan.FromMinutes(1);

    public int PerEndpointPermitLimit { get; set; } = 100;
    public TimeSpan EndpointWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Optional tier-specific tenant permit limits (e.g., "starter" => 60, "enterprise" => 600).
    /// </summary>
    public Dictionary<string, int> TierPermitLimits { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["starter"] = 60,
        ["pro"] = 240,
        ["enterprise"] = 1200
    };
}

/// <summary>
/// Registers layered (per-tenant + per-user + per-endpoint + concurrency) rate limiting using
/// validated <see cref="ITenantContext"/> state rather than untrusted inbound headers.
/// </summary>
public static class TenantRateLimitingExtensions
{
    public static IServiceCollection AddMultiTenantRateLimiting(
        this IServiceCollection services,
        Action<TenantRateLimitingOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new TenantRateLimitingOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);

        services.AddRateLimiter(limiterOptions =>
        {
            limiterOptions.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiterOptions.OnRejected = async (context, cancellationToken) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                }

                var correlationId = context.HttpContext.TraceIdentifier;
                await TenantProblemDetailsWriter.WriteAsync(
                    context.HttpContext,
                    StatusCodes.Status429TooManyRequests,
                    "tenant.rate_limit_exceeded",
                    "Too Many Requests",
                    "Rate or concurrency limit exceeded for this tenant, user, or endpoint.",
                    correlationId,
                    cancellationToken).ConfigureAwait(false);
            };

            limiterOptions.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                // 1. Per-tenant request rate (scaled by plan tier)
                PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
                {
                    var tenant = httpContext.RequestServices.GetService<ITenantContextAccessor>()?.Current;
                    if (tenant is null || tenant.IsBypassActive)
                    {
                        return RateLimitPartition.GetNoLimiter("global");
                    }

                    var limit = options.TierPermitLimits.TryGetValue(tenant.Tier, out var tierLimit)
                        ? tierLimit
                        : options.DefaultTenantPermitLimit;

                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"t:{tenant.TenantId}:{tenant.Tier}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = limit,
                            Window = options.TenantWindow,
                            QueueLimit = 0
                        });
                }),

                // 2. Per-tenant concurrency cap (prevents noisy-neighbor thread/DB exhaustion)
                PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
                {
                    var tenant = httpContext.RequestServices.GetService<ITenantContextAccessor>()?.Current;
                    if (tenant is null || tenant.IsBypassActive)
                    {
                        return RateLimitPartition.GetNoLimiter("global-conc");
                    }

                    return RateLimitPartition.GetConcurrencyLimiter(
                        partitionKey: $"tc:{tenant.TenantId}",
                        factory: _ => new ConcurrencyLimiterOptions
                        {
                            PermitLimit = options.DefaultTenantConcurrencyLimit,
                            QueueLimit = 0
                        });
                }),

                // 3. Per-user request rate within a tenant
                PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
                {
                    var tenant = httpContext.RequestServices.GetService<ITenantContextAccessor>()?.Current;
                    var subject = httpContext.User.FindFirstValue("sub")
                        ?? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);

                    if (tenant is null || string.IsNullOrWhiteSpace(subject))
                    {
                        return RateLimitPartition.GetNoLimiter("anon-user");
                    }

                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"tu:{tenant.TenantId}:{subject}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = options.PerUserPermitLimit,
                            Window = options.UserWindow,
                            QueueLimit = 0
                        });
                }),

                // 4. Per-endpoint request rate within a tenant
                PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
                {
                    var tenant = httpContext.RequestServices.GetService<ITenantContextAccessor>()?.Current;
                    var endpointKey = httpContext.GetEndpoint()?.DisplayName ?? httpContext.Request.Path.Value ?? "unknown";

                    if (tenant is null)
                    {
                        return RateLimitPartition.GetNoLimiter("global-ep");
                    }

                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"te:{tenant.TenantId}:{endpointKey}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = options.PerEndpointPermitLimit,
                            Window = options.EndpointWindow,
                            QueueLimit = 0
                        });
                }));
        });

        return services;
    }
}
