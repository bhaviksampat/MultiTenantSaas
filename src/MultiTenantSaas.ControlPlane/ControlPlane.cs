using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Core.Lifecycle;

namespace MultiTenantSaas.ControlPlane;

/// <summary>
/// Explicit Control Plane boundary options enforcing isolated service credentials/identity (ADR-004).
/// </summary>
public sealed class ControlPlaneOptions
{
    public string RequiredAdminRole { get; set; } = "control-plane-admin";
    public int MaxProvisioningRetries { get; set; } = 3;
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(25);
}

public interface ITenantRegistryWriter : ITenantStore
{
    ValueTask UpsertAsync(TenantMetadata metadata, CancellationToken cancellationToken = default);
}

public interface ITenantLockProvider
{
    Task<IDisposable> AcquireLockAsync(string resourceKey, CancellationToken cancellationToken = default);
}

public interface IProvisioningStep
{
    string Name { get; }
    Task ExecuteAsync(TenantMetadata tenant, CancellationToken cancellationToken = default);
    Task CompensateAsync(TenantMetadata tenant, CancellationToken cancellationToken = default);
}

public sealed record ProvisionTenantRequest(
    string Slug,
    string DisplayName,
    IsolationMode IsolationMode,
    string Tier,
    string IdempotencyKey);

public sealed record ProvisionTenantResult(
    TenantMetadata Tenant,
    bool WasIdempotentReplay,
    int ExecutedSteps,
    bool Compensated);

public sealed class InMemoryTenantRegistry : ITenantRegistryWriter
{
    private readonly ConcurrentDictionary<TenantId, TenantMetadata> _byId = new();
    private readonly ConcurrentDictionary<TenantSlug, TenantId> _slugs = new();

    public ValueTask<TenantMetadata?> FindByIdAsync(TenantId tenantId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_byId.TryGetValue(tenantId, out var m) ? m : null);

    public ValueTask<TenantMetadata?> FindBySlugAsync(TenantSlug slug, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_slugs.TryGetValue(slug, out var id) && _byId.TryGetValue(id, out var m) ? m : null);

    public ValueTask<IReadOnlyList<TenantId>> ListActiveIdsAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<TenantId>>(
            _byId.Values.Where(v => v.Status == TenantStatus.Active).Select(v => v.TenantId).ToList());

    public ValueTask UpsertAsync(TenantMetadata metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        _byId.AddOrUpdate(
            metadata.TenantId,
            metadata,
            (_, existing) =>
            {
                if (metadata.MetadataVersion < existing.MetadataVersion)
                {
                    throw new TenantStateTransitionException(
                        metadata.TenantId,
                        existing.Status,
                        metadata.Status,
                        $"Stale write rejected: incoming version {metadata.MetadataVersion} < current {existing.MetadataVersion}.");
                }

                return metadata;
            });

        _slugs[metadata.TenantSlug] = metadata.TenantId;
        return ValueTask.CompletedTask;
    }
}

public sealed class InMemoryTenantLockProvider : ITenantLockProvider, IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireLockAsync(string resourceKey, CancellationToken cancellationToken = default)
    {
        var sem = _locks.GetOrAdd(resourceKey, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Releaser(sem);
    }

    public void Dispose()
    {
        foreach (var sem in _locks.Values)
        {
            sem.Dispose();
        }

        _locks.Clear();
    }

    private sealed class Releaser(SemaphoreSlim sem) : IDisposable
    {
        public void Dispose() => sem.Release();
    }
}

/// <summary>
/// Idempotent, locked, retryable provisioning orchestrator with compensating actions and
/// optimistic concurrency protection against concurrent <c>Suspend</c> races (ADR-006).
/// </summary>
public sealed class TenantProvisioningOrchestrator
{
    private readonly ITenantRegistryWriter _registry;
    private readonly ITenantIdGenerator _idGenerator;
    private readonly ITenantLockProvider _lockProvider;
    private readonly IReadOnlyList<IProvisioningStep> _steps;
    private readonly ITenantAuditDispatcher _auditDispatcher;
    private readonly ControlPlaneOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, TenantId> _idempotencyKeys = new(StringComparer.Ordinal);

    public TenantProvisioningOrchestrator(
        ITenantRegistryWriter registry,
        ITenantIdGenerator idGenerator,
        ITenantLockProvider lockProvider,
        IEnumerable<IProvisioningStep> steps,
        ITenantAuditDispatcher auditDispatcher,
        ControlPlaneOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(idGenerator);
        ArgumentNullException.ThrowIfNull(lockProvider);
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(auditDispatcher);

        _registry = registry;
        _idGenerator = idGenerator;
        _lockProvider = lockProvider;
        _steps = steps.ToList();
        _auditDispatcher = auditDispatcher;
        _options = options ?? new ControlPlaneOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ProvisionTenantResult> ProvisionAsync(
        ProvisionTenantRequest request,
        string actorId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.IdempotencyKey);

        var slug = TenantSlug.Parse(request.Slug, System.Globalization.CultureInfo.InvariantCulture);

        using var idemLock = await _lockProvider.AcquireLockAsync($"idem:{request.IdempotencyKey}", cancellationToken)
            .ConfigureAwait(false);

        if (_idempotencyKeys.TryGetValue(request.IdempotencyKey, out var existingId))
        {
            var existing = await _registry.FindByIdAsync(existingId, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return new ProvisionTenantResult(existing, WasIdempotentReplay: true, ExecutedSteps: 0, Compensated: false);
            }
        }

        var now = _timeProvider.GetUtcNow();
        var pending = new TenantMetadata(
            TenantId: _idGenerator.NewId(),
            TenantSlug: slug,
            DisplayName: request.DisplayName.Trim(),
            Status: TenantStatus.Pending,
            IsolationMode: request.IsolationMode,
            Tier: request.Tier.Trim().ToLowerInvariant(),
            MetadataVersion: 1,
            Storage: new TenantStorageDescriptor(
                request.IsolationMode,
                SchemaName: request.IsolationMode == IsolationMode.SchemaPerTenant ? $"t_{slug.Value.Replace('-', '_')}" : null),
            UpdatedAtUtc: now);

        await _registry.UpsertAsync(pending, cancellationToken).ConfigureAwait(false);
        _idempotencyKeys[request.IdempotencyKey] = pending.TenantId;

        var provisioning = TenantLifecycleStateMachine.Transition(pending, TenantStatus.Provisioning, pending.MetadataVersion, now);
        await _registry.UpsertAsync(provisioning, cancellationToken).ConfigureAwait(false);

        var completedSteps = new List<IProvisioningStep>();
        try
        {
            foreach (var step in _steps)
            {
                await ExecuteWithRetryAsync(step, provisioning, cancellationToken).ConfigureAwait(false);
                completedSteps.Add(step);
            }

            // Re-read latest state to detect concurrent Suspend racing with Provisioning!
            var latest = await _registry.FindByIdAsync(provisioning.TenantId, cancellationToken).ConfigureAwait(false)
                ?? throw new TenantResolutionException("tenant.unknown", "Tenant disappeared during provisioning.");

            if (latest.Status != TenantStatus.Provisioning)
            {
                // Concurrent Suspend (or other transition) won; NEVER overwrite it with Active.
                return new ProvisionTenantResult(latest, WasIdempotentReplay: false, completedSteps.Count, Compensated: false);
            }

            var active = TenantLifecycleStateMachine.Transition(
                latest,
                TenantStatus.Active,
                latest.MetadataVersion,
                _timeProvider.GetUtcNow());

            await _registry.UpsertAsync(active, cancellationToken).ConfigureAwait(false);

            // Synchronous durable audit confirmation required before reporting provisioning success (ADR-004).
            await _auditDispatcher.DispatchAsync(
                new TenantAuditEvent(
                    Guid.CreateVersion7(),
                    "controlplane.tenant.provisioned",
                    _timeProvider.GetUtcNow(),
                    active.TenantId,
                    actorId,
                    request.IdempotencyKey,
                    "Allowed",
                    $"Provisioned tenant '{active.TenantSlug}' ({active.IsolationMode})."),
                overridePolicy: AuditFailurePolicy.FailClosed,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return new ProvisionTenantResult(active, WasIdempotentReplay: false, completedSteps.Count, Compensated: false);
        }
        catch (Exception ex)
        {
            for (var i = completedSteps.Count - 1; i >= 0; i--)
            {
                await completedSteps[i].CompensateAsync(provisioning, cancellationToken).ConfigureAwait(false);
            }

            var latest = await _registry.FindByIdAsync(provisioning.TenantId, cancellationToken).ConfigureAwait(false);
            if (latest is not null && latest.Status == TenantStatus.Provisioning)
            {
                var failed = TenantLifecycleStateMachine.Transition(
                    latest,
                    TenantStatus.Failed,
                    latest.MetadataVersion,
                    _timeProvider.GetUtcNow());
                await _registry.UpsertAsync(failed, cancellationToken).ConfigureAwait(false);
            }

            await _auditDispatcher.DispatchAsync(
                new TenantAuditEvent(
                    Guid.CreateVersion7(),
                    "controlplane.tenant.provisioning_failed",
                    _timeProvider.GetUtcNow(),
                    provisioning.TenantId,
                    actorId,
                    request.IdempotencyKey,
                    "Failed",
                    ex.Message),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            throw;
        }
    }

    public async Task<TenantMetadata> ChangeStatusAsync(
        TenantId tenantId,
        TenantStatus targetStatus,
        long expectedVersion,
        string actorId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        using var lockHandle = await _lockProvider.AcquireLockAsync($"tenant:{tenantId}", cancellationToken)
            .ConfigureAwait(false);

        var current = await _registry.FindByIdAsync(tenantId, cancellationToken).ConfigureAwait(false)
            ?? throw new TenantResolutionException("tenant.unknown", $"Tenant '{tenantId}' not found.");

        var updated = TenantLifecycleStateMachine.Transition(current, targetStatus, expectedVersion, _timeProvider.GetUtcNow());
        await _registry.UpsertAsync(updated, cancellationToken).ConfigureAwait(false);

        // Synchronous durable audit confirmation required before reporting status change success (ADR-004).
        await _auditDispatcher.DispatchAsync(
            new TenantAuditEvent(
                Guid.CreateVersion7(),
                "controlplane.tenant.status_changed",
                _timeProvider.GetUtcNow(),
                tenantId,
                actorId,
                Guid.NewGuid().ToString("N"),
                "Allowed",
                $"{current.Status} -> {targetStatus}: {reason}"),
            overridePolicy: AuditFailurePolicy.FailClosed,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return updated;
    }

    private async Task ExecuteWithRetryAsync(IProvisioningStep step, TenantMetadata tenant, CancellationToken ct)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt <= _options.MaxProvisioningRetries; attempt++)
        {
            try
            {
                await step.ExecuteAsync(tenant, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < _options.MaxProvisioningRetries)
            {
                lastError = ex;
                var delay = TimeSpan.FromMilliseconds(_options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt));
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException($"Provisioning step '{step.Name}' failed after retries.", lastError);
    }
}

/// <summary>
/// Simple tier-driven feature flag evaluation contract.
/// </summary>
public interface ITenantFeatureGate
{
    bool IsEnabled(string featureName, string tier);
}

public sealed class TierTenantFeatureGate : ITenantFeatureGate
{
    private readonly Dictionary<string, HashSet<string>> _featureTiers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sso"] = new(StringComparer.OrdinalIgnoreCase) { "enterprise" },
        ["custom-domain"] = new(StringComparer.OrdinalIgnoreCase) { "pro", "enterprise" },
        ["api-access"] = new(StringComparer.OrdinalIgnoreCase) { "starter", "pro", "enterprise" }
    };

    public bool IsEnabled(string featureName, string tier) =>
        _featureTiers.TryGetValue(featureName, out var tiers) && tiers.Contains(tier);
}

public static class ControlPlaneExtensions
{
    public static IServiceCollection AddMultiTenantControlPlane(
        this IServiceCollection services,
        Action<ControlPlaneOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new ControlPlaneOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<InMemoryTenantRegistry>();
        services.TryAddSingleton<ITenantRegistryWriter>(sp => sp.GetRequiredService<InMemoryTenantRegistry>());
        services.TryAddSingleton<ITenantStore>(sp => sp.GetRequiredService<InMemoryTenantRegistry>());
        services.TryAddSingleton<ITenantLockProvider, InMemoryTenantLockProvider>();
        services.TryAddSingleton<ITenantFeatureGate, TierTenantFeatureGate>();
        services.TryAddScoped<TenantProvisioningOrchestrator>();
        return services;
    }

    /// <summary>
    /// Maps optional Control Plane Minimal API endpoints enforcing explicit Control Plane admin role checks.
    /// Intended ONLY for the isolated Control Plane deployment — never co-host with Data Plane APIs in production (ADR-004).
    /// </summary>
    public static IEndpointRouteBuilder MapTenantControlPlane(this IEndpointRouteBuilder endpoints, string prefix = "/platform")
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var options = endpoints.ServiceProvider.GetService<ControlPlaneOptions>() ?? new ControlPlaneOptions();
        var group = endpoints.MapGroup(prefix)
            .AddEndpointFilter(async (ctx, next) =>
            {
                var user = ctx.HttpContext.User;
                if (user?.Identity?.IsAuthenticated != true || !user.IsInRole(options.RequiredAdminRole))
                {
                    return Results.Problem(
                        title: "Control Plane Access Denied",
                        detail: $"Requires authenticated role '{options.RequiredAdminRole}'. Data Plane identities cannot access Control Plane endpoints.",
                        statusCode: StatusCodes.Status403Forbidden);
                }

                return await next(ctx).ConfigureAwait(false);
            });

        group.MapPost("/tenants", async (
            ProvisionTenantRequest request,
            TenantProvisioningOrchestrator orchestrator,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var actor = httpContext.User.Identity?.Name ?? "control-plane-admin";
            var result = await orchestrator.ProvisionAsync(request, actor, ct).ConfigureAwait(false);
            return Results.Created($"{prefix}/tenants/{result.Tenant.TenantId}", result);
        });

        group.MapGet("/tenants/{id:guid}", async (Guid id, ITenantStore store, CancellationToken ct) =>
        {
            var found = await store.FindByIdAsync(new TenantId(id), ct).ConfigureAwait(false);
            return found is null ? Results.NotFound() : Results.Ok(found);
        });

        group.MapPost("/tenants/{id:guid}/status", async (
            Guid id,
            ChangeStatusRequest request,
            TenantProvisioningOrchestrator orchestrator,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var actor = httpContext.User.Identity?.Name ?? "control-plane-admin";
            var updated = await orchestrator.ChangeStatusAsync(
                new TenantId(id),
                request.TargetStatus,
                request.ExpectedVersion,
                actor,
                request.Reason,
                ct).ConfigureAwait(false);
            return Results.Ok(updated);
        });

        group.MapPost("/bypass", async (
            RequestBypassPayload request,
            MultiTenantSaas.Abstractions.Authorization.IBypassAuthorizationService bypassService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var actor = httpContext.User.Identity?.Name ?? "control-plane-admin";
            var principal = new MultiTenantSaas.Abstractions.Authorization.TenantPrincipalContext(
                IsAuthenticated: true,
                SubjectId: actor,
                IsPlatformAdmin: true,
                AuthorizedTenants: new HashSet<TenantId>(),
                Roles: [options.RequiredAdminRole]);

            var targets = request.TargetTenantIds is { Count: > 0 }
                ? new HashSet<TenantId>(request.TargetTenantIds.Select(TenantId.From))
                : null;

            var grant = await bypassService.AuthorizeBypassAsync(
                principal,
                request.Reason,
                targets,
                TimeSpan.FromMinutes(request.DurationMinutes),
                httpContext.TraceIdentifier,
                ct).ConfigureAwait(false);

            return Results.Ok(grant);
        });

        return endpoints;
    }
}

public sealed record ChangeStatusRequest(TenantStatus TargetStatus, long ExpectedVersion, string Reason);

public sealed record RequestBypassPayload(string Reason, int DurationMinutes, IReadOnlyList<Guid>? TargetTenantIds = null);
