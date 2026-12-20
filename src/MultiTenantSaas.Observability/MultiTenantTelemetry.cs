using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Observability;

/// <summary>
/// Centralized OpenTelemetry instrumentation enforcing ADR-005 cardinality rules:
/// <c>tenant.id</c> is emitted ONLY on <see cref="Activity"/> traces and structured log scopes —
/// NEVER as a <see cref="Meter"/> metric dimension (prevents unbounded time-series cardinality).
/// </summary>
public sealed class MultiTenantTelemetry : IDisposable
{
    public const string SourceName = "MultiTenantSaas";
    public const string MeterName = "MultiTenantSaas";

    private readonly ActivitySource _activitySource = new(SourceName, "1.0.0");
    private readonly Meter _meter = new(MeterName, "1.0.0");

    private readonly Counter<long> _requestsCounter;
    private readonly Counter<long> _isolationViolationsCounter;
    private readonly Counter<long> _provisioningFailuresCounter;
    private readonly Counter<long> _cacheQuotaRejectionsCounter;

    public MultiTenantTelemetry()
    {
        _requestsCounter = _meter.CreateCounter<long>(
            "multitenantsaas.requests",
            unit: "requests",
            description: "Tenant-scoped requests with bounded dimensions (tier, isolation.mode, outcome).");

        _isolationViolationsCounter = _meter.CreateCounter<long>(
            "multitenantsaas.isolation_violations",
            unit: "violations",
            description: "Security/isolation violations with bounded dimensions (violation.type, isolation.mode).");

        _provisioningFailuresCounter = _meter.CreateCounter<long>(
            "multitenantsaas.provisioning_failures",
            unit: "failures",
            description: "Tenant provisioning failures with bounded dimensions (isolation.mode, reason).");

        _cacheQuotaRejectionsCounter = _meter.CreateCounter<long>(
            "multitenantsaas.cache_quota_rejections",
            unit: "rejections",
            description: "Cache writes rejected by per-tenant entry/byte quotas (bounded dimensions).");
    }

    public Activity? StartTenantActivity(string operationName, ITenantContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var activity = _activitySource.StartActivity(operationName, ActivityKind.Internal);
        if (activity is not null)
        {
            // tenant.id is safe on traces (high-cardinality friendly), NEVER on metrics.
            activity.SetTag("tenant.id", context.TenantId.ToString());
            activity.SetTag("tenant.slug", context.TenantSlug.Value);
            activity.SetTag("tenant.tier", context.Tier);
            activity.SetTag("tenant.isolation", context.IsolationMode.ToString());
            activity.SetTag("tenant.correlation_id", context.CorrelationId);
        }

        return activity;
    }

    public static IDisposable? BeginLogScope(ILogger logger, ITenantContext context)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(context);

        return logger.BeginScope(new Dictionary<string, object?>
        {
            ["TenantId"] = context.TenantId.ToString(),
            ["TenantTier"] = context.Tier,
            ["IsolationMode"] = context.IsolationMode.ToString(),
            ["CorrelationId"] = context.CorrelationId
        });
    }

    public void RecordRequest(string tier, IsolationMode isolationMode, string outcome) =>
        _requestsCounter.Add(1,
            new KeyValuePair<string, object?>("tenant.tier", NormalizeTier(tier)),
            new KeyValuePair<string, object?>("isolation.mode", isolationMode.ToString()),
            new KeyValuePair<string, object?>("outcome", outcome));

    public void RecordIsolationViolation(string violationType, IsolationMode isolationMode) =>
        _isolationViolationsCounter.Add(1,
            new KeyValuePair<string, object?>("violation.type", violationType),
            new KeyValuePair<string, object?>("isolation.mode", isolationMode.ToString()));

    public void RecordProvisioningFailure(IsolationMode isolationMode, string reason) =>
        _provisioningFailuresCounter.Add(1,
            new KeyValuePair<string, object?>("isolation.mode", isolationMode.ToString()),
            new KeyValuePair<string, object?>("reason", reason));

    public void RecordCacheQuotaRejection(string tier, string quotaType) =>
        _cacheQuotaRejectionsCounter.Add(1,
            new KeyValuePair<string, object?>("tenant.tier", NormalizeTier(tier)),
            new KeyValuePair<string, object?>("quota.type", quotaType));

    public void Dispose()
    {
        _activitySource.Dispose();
        _meter.Dispose();
    }

    private static string NormalizeTier(string tier) =>
        tier is "starter" or "pro" or "enterprise" ? tier : "other";
}
