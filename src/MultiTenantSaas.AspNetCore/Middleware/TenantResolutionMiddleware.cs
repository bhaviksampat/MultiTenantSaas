using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Abstractions.Resolution;
using MultiTenantSaas.AspNetCore.Authorization;
using MultiTenantSaas.AspNetCore.Endpoints;
using MultiTenantSaas.AspNetCore.Options;
using MultiTenantSaas.AspNetCore.ProblemDetails;
using MultiTenantSaas.Core.Context;
using MultiTenantSaas.Observability;

namespace MultiTenantSaas.AspNetCore.Middleware;

/// <summary>
/// Enforces the mandatory ADR-001 8-step request pipeline:
/// 1. Authentication (via UseAuthentication before this middleware)
/// 2. Resolve tenant candidates
/// 3. Validate tenant metadata &amp; 8-state lifecycle status
/// 4. Authorize principal against requested tenant
/// 5. Reject conflicting authoritative or spoofed identities
/// 6. Establish immutable ITenantContext scope
/// 7. Execute endpoint
/// 8. Dispose &amp; restore tenant context in finally
/// </summary>
public sealed class TenantResolutionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly MultiTenantSaasAspNetCoreOptions _options;
    private readonly TimeProvider _timeProvider;

    public TenantResolutionMiddleware(
        RequestDelegate next,
        IOptions<MultiTenantSaasAspNetCoreOptions> options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _next = next;
        _options = options.Value;
        _timeProvider = timeProvider;
    }

    public async Task InvokeAsync(
        HttpContext httpContext,
        ITenantResolver resolver,
        ITenantStore tenantStore,
        ITenantMetadataCache metadataCache,
        ITenantPrincipalFactory principalFactory,
        ITenantAuthorizationService authorizationService,
        ITenantScopeFactory scopeFactory,
        ITenantAuditDispatcher auditDispatcher)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var correlationId = ResolveCorrelationId(httpContext);
        httpContext.Response.Headers[_options.CorrelationIdHeader] = correlationId;

        var endpoint = httpContext.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<GlobalEndpointAttribute>() is not null)
        {
            await _next(httpContext).ConfigureAwait(false);
            return;
        }

        // Step 1 already ran (UseAuthentication). Extract principal context for Step 4 & hint rules.
        var principal = await principalFactory.CreateAsync(httpContext, httpContext.RequestAborted)
            .ConfigureAwait(false);

        // Step 2: Resolve tenant candidates (NEVER authorizes access).
        var resolution = await resolver.ResolveAsync(httpContext.RequestAborted).ConfigureAwait(false);
        if (!resolution.IsResolved)
        {
            var (statusCode, title) = resolution.Status switch
            {
                TenantResolutionStatus.Conflict => (StatusCodes.Status403Forbidden, "Tenant Identity Conflict"),
                TenantResolutionStatus.Invalid => (StatusCodes.Status400BadRequest, "Invalid Tenant Identifier"),
                _ => (StatusCodes.Status400BadRequest, "Tenant Identifier Required")
            };

            if (resolution.Status is TenantResolutionStatus.Conflict or TenantResolutionStatus.Invalid)
            {
                await TryAuditAsync(
                    auditDispatcher,
                    resolution.Status == TenantResolutionStatus.Conflict ? "tenant.identity_conflict" : "tenant.resolution_invalid",
                    tenantId: null,
                    principal.SubjectId,
                    correlationId,
                    resolution.FailureReason ?? title,
                    httpContext.RequestAborted).ConfigureAwait(false);
            }

            await TenantProblemDetailsWriter.WriteAsync(
                httpContext,
                statusCode,
                resolution.FailureCode ?? "tenant.missing",
                title,
                resolution.FailureReason ?? "A valid tenant identifier is required.",
                correlationId,
                httpContext.RequestAborted).ConfigureAwait(false);
            return;
        }

        // Step 3: Load tenant metadata & enforce 8-state TenantStatus rules.
        var metadata = await LoadMetadataAsync(resolution, metadataCache, tenantStore, httpContext.RequestAborted)
            .ConfigureAwait(false);
        if (metadata is null)
        {
            await TenantProblemDetailsWriter.WriteAsync(
                httpContext,
                StatusCodes.Status404NotFound,
                "tenant.unknown",
                "Tenant Not Found",
                "The requested tenant does not exist.",
                correlationId,
                httpContext.RequestAborted).ConfigureAwait(false);
            return;
        }

        var isMutating = IsMutatingMethod(httpContext.Request.Method);
        if (!TenantLifecyclePolicy.AllowsReads(metadata.Status))
        {
            var statusCode = metadata.Status is TenantStatus.Suspended or TenantStatus.Offboarding
                ? StatusCodes.Status423Locked
                : StatusCodes.Status403Forbidden;

            await TryAuditAsync(
                auditDispatcher,
                "tenant.status_denied",
                metadata.TenantId,
                principal.SubjectId,
                correlationId,
                $"Blocked request because tenant status is '{metadata.Status}'.",
                httpContext.RequestAborted).ConfigureAwait(false);

            await TenantProblemDetailsWriter.WriteAsync(
                httpContext,
                statusCode,
                "tenant.status_disallowed",
                "Tenant Unavailable",
                $"Tenant access is currently unavailable due to status '{metadata.Status}'.",
                correlationId,
                httpContext.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (isMutating && !TenantLifecyclePolicy.AllowsWrites(metadata.Status))
        {
            await TryAuditAsync(
                auditDispatcher,
                "tenant.read_only_write_denied",
                metadata.TenantId,
                principal.SubjectId,
                correlationId,
                $"Blocked mutating '{httpContext.Request.Method}' request while tenant is '{metadata.Status}'.",
                httpContext.RequestAborted).ConfigureAwait(false);

            await TenantProblemDetailsWriter.WriteAsync(
                httpContext,
                StatusCodes.Status403Forbidden,
                "tenant.read_only",
                "Tenant Is Read-Only",
                "Mutating operations are not allowed while the tenant is in ReadOnly status.",
                correlationId,
                httpContext.RequestAborted).ConfigureAwait(false);
            return;
        }

        // Step 5: Explicitly detect authoritative identity conflicts BEFORE authorization (both checks remain mandatory).
        var authoritativeCandidates = resolution.Candidates
            .Where(c => c.TrustLevel == TrustLevel.Authoritative && c.HasIdentifier)
            .ToList();
        var hasAuthoritativeConflict = authoritativeCandidates.Any(auth =>
            (auth.TenantId is { IsEmpty: false } aid && aid != metadata.TenantId) ||
            (auth.Slug is { IsEmpty: false } aslug && aslug != metadata.TenantSlug));

        if (hasAuthoritativeConflict)
        {
            var telemetrySvc = httpContext.RequestServices.GetService(typeof(MultiTenantTelemetry)) as MultiTenantTelemetry;
            telemetrySvc?.RecordIsolationViolation("authoritative_conflict", metadata.IsolationMode);

            await TryAuditAsync(
                auditDispatcher,
                "tenant.identity_conflict",
                metadata.TenantId,
                principal.SubjectId,
                correlationId,
                "Authoritative tenant candidate conflicted with resolved tenant metadata.",
                httpContext.RequestAborted).ConfigureAwait(false);

            await TenantProblemDetailsWriter.WriteAsync(
                httpContext,
                StatusCodes.Status403Forbidden,
                "tenant.authoritative_conflict",
                "Tenant Identity Conflict",
                "Authoritative identity sources conflict with the resolved tenant.",
                correlationId,
                httpContext.RequestAborted).ConfigureAwait(false);
            return;
        }

        // Step 6: Authorize principal against resolved tenant (also re-checks hint conflicts & memberships).
        var authz = await authorizationService.AuthorizeAsync(
            principal,
            metadata,
            resolution.Candidates,
            httpContext.RequestAborted).ConfigureAwait(false);

        if (!authz.IsAllowed)
        {
            var statusCode = authz.FailureCode == "tenant.unauthenticated"
                ? StatusCodes.Status401Unauthorized
                : StatusCodes.Status403Forbidden;

            if (authz.IsSecurityViolation || authz.IsIdentityConflict)
            {
                var telemetrySvc = httpContext.RequestServices.GetService(typeof(MultiTenantTelemetry)) as MultiTenantTelemetry;
                telemetrySvc?.RecordIsolationViolation(
                    authz.IsIdentityConflict ? "identity_conflict" : "authorization_denied",
                    metadata.IsolationMode);

                await TryAuditAsync(
                    auditDispatcher,
                    authz.IsIdentityConflict ? "tenant.identity_conflict" : "tenant.authorization_denied",
                    metadata.TenantId,
                    principal.SubjectId,
                    correlationId,
                    authz.FailureReason ?? "Tenant authorization denied.",
                    httpContext.RequestAborted).ConfigureAwait(false);
            }

            await TenantProblemDetailsWriter.WriteAsync(
                httpContext,
                statusCode,
                authz.FailureCode ?? "tenant.forbidden",
                authz.IsIdentityConflict ? "Tenant Identity Conflict" : "Tenant Access Denied",
                authz.FailureReason ?? "You are not authorized to access this tenant.",
                correlationId,
                httpContext.RequestAborted).ConfigureAwait(false);
            return;
        }

        // Hint-only unauthenticated access is restricted to safe read-only HTTP verbs.
        if (!principal.IsAuthenticated && isMutating)
        {
            await TenantProblemDetailsWriter.WriteAsync(
                httpContext,
                StatusCodes.Status403Forbidden,
                "tenant.hint_write_disallowed",
                "Write Operation Forbidden",
                "Unauthenticated hint-only tenant requests may only perform read-only operations.",
                correlationId,
                httpContext.RequestAborted).ConfigureAwait(false);
            return;
        }

        // Step 6: Establish validated, immutable ITenantContext scope.
        var tenantContext = TenantContext.FromMetadata(
            metadata,
            correlationId,
            principal.IsAuthenticated,
            _timeProvider.GetUtcNow());

        var telemetry = httpContext.RequestServices.GetService(typeof(MultiTenantTelemetry)) as MultiTenantTelemetry;
        using var activity = telemetry?.StartTenantActivity("tenant.request", tenantContext);

        // Step 7 & 8: Execute endpoint and unconditionally dispose/restore context.
        using (scopeFactory.BeginScope(tenantContext))
        {
            await _next(httpContext).ConfigureAwait(false);
        }

        telemetry?.RecordRequest(metadata.Tier, metadata.IsolationMode, httpContext.Response.StatusCode < 400 ? "ok" : "error");
    }

    private string ResolveCorrelationId(HttpContext httpContext)
    {
        if (httpContext.Request.Headers.TryGetValue(_options.CorrelationIdHeader, out var values) &&
            !string.IsNullOrWhiteSpace(values[0]))
        {
            return values[0]!.Trim();
        }

        return httpContext.TraceIdentifier;
    }

    private static bool IsMutatingMethod(string method) =>
        HttpMethods.IsPost(method) ||
        HttpMethods.IsPut(method) ||
        HttpMethods.IsPatch(method) ||
        HttpMethods.IsDelete(method);

    private static async ValueTask<TenantMetadata?> LoadMetadataAsync(
        TenantResolutionResult resolution,
        ITenantMetadataCache cache,
        ITenantStore store,
        CancellationToken cancellationToken)
    {
        if (resolution.TenantId is { IsEmpty: false } id)
        {
            if (cache.TryGetById(id, out var cached))
            {
                return cached;
            }

            var loaded = await store.FindByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (loaded is not null)
            {
                cache.Store(loaded);
            }

            return loaded;
        }

        if (resolution.Slug is { IsEmpty: false } slug)
        {
            if (cache.TryGetBySlug(slug, out var cached))
            {
                return cached;
            }

            var loaded = await store.FindBySlugAsync(slug, cancellationToken).ConfigureAwait(false);
            if (loaded is not null)
            {
                cache.Store(loaded);
            }

            return loaded;
        }

        return null;
    }

    private async ValueTask TryAuditAsync(
        ITenantAuditDispatcher dispatcher,
        string eventType,
        TenantId? tenantId,
        string? actorId,
        string correlationId,
        string reason,
        CancellationToken cancellationToken)
    {
        if (!_options.AuditSecurityRejections)
        {
            return;
        }

        var auditEvent = new TenantAuditEvent(
            EventId: Guid.CreateVersion7(),
            EventType: eventType,
            OccurredAtUtc: _timeProvider.GetUtcNow(),
            TenantId: tenantId,
            ActorId: actorId,
            CorrelationId: correlationId,
            Outcome: "Denied",
            Reason: reason);

        await dispatcher.DispatchAsync(auditEvent, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
