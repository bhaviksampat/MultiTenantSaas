using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Jobs;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Core.Context;

namespace MultiTenantSaas.BackgroundJobs;

/// <summary>
/// Serializes and rehydrates explicit <see cref="TenantWorkItem{TPayload}"/> envelopes so background jobs
/// never rely on ambient AsyncLocal flow (ADR-002).
/// </summary>
public static class TenantWorkItemEnvelope
{
    public static TenantWorkItem<TPayload> Create<TPayload>(
        ITenantContext context,
        TPayload payload,
        string? idempotencyKey = null,
        string? actorId = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.TenantId.IsEmpty)
        {
            throw new TenantContextMissingException("Cannot create a TenantWorkItem without an active TenantId.");
        }

        var jobId = Guid.CreateVersion7();
        return new TenantWorkItem<TPayload>(
            JobId: jobId,
            TenantId: context.TenantId,
            MetadataVersion: context.MetadataVersion,
            CorrelationId: context.CorrelationId,
            IdempotencyKey: string.IsNullOrWhiteSpace(idempotencyKey) ? jobId.ToString("N") : idempotencyKey.Trim(),
            ActorId: actorId,
            EnqueuedAtUtc: (timeProvider ?? TimeProvider.System).GetUtcNow(),
            Payload: payload);
    }

    public static string Serialize<TPayload>(TenantWorkItem<TPayload> item) =>
        JsonSerializer.Serialize(item);

    public static TenantWorkItem<TPayload> Deserialize<TPayload>(string json) =>
        JsonSerializer.Deserialize<TenantWorkItem<TPayload>>(json)
        ?? throw new InvalidOperationException("Failed to deserialize TenantWorkItem envelope.");
}

public interface ITenantJobHandler<in TPayload>
{
    Task HandleAsync(TPayload payload, ITenantWorkItem<TPayload> envelope, CancellationToken cancellationToken = default);
}

public sealed record JobExecutionResult(bool Executed, bool SkippedDuplicate, string? SkipReason = null);

/// <summary>
/// Executes <see cref="ITenantWorkItem{TPayload}"/> envelopes inside a fresh <see cref="IServiceScope"/>,
/// validating current tenant status, metadata version freshness, and idempotency before rehydrating
/// an immutable <see cref="ITenantContext"/>.
/// </summary>
public sealed class TenantWorkItemProcessor
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<(TenantId TenantId, string IdempotencyKey), byte> _processedKeys = new();

    public TenantWorkItemProcessor(IServiceScopeFactory scopeFactory, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<JobExecutionResult> ProcessAsync<TPayload>(
        ITenantWorkItem<TPayload> workItem,
        Func<IServiceProvider, TPayload, ITenantWorkItem<TPayload>, CancellationToken, Task> handler,
        bool rejectStaleMetadataVersion = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        ArgumentNullException.ThrowIfNull(handler);

        if (workItem.TenantId.IsEmpty)
        {
            throw new TenantContextMissingException("Work item envelope is missing TenantId.");
        }

        var dedupKey = (workItem.TenantId, workItem.IdempotencyKey);
        if (!_processedKeys.TryAdd(dedupKey, 0))
        {
            return new JobExecutionResult(Executed: false, SkippedDuplicate: true, SkipReason: "duplicate_idempotency_key");
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ITenantStore>();
            var tenantScopeFactory = scope.ServiceProvider.GetRequiredService<ITenantScopeFactory>();

            var metadata = await store.FindByIdAsync(workItem.TenantId, cancellationToken).ConfigureAwait(false);
            if (metadata is null)
            {
                return new JobExecutionResult(false, false, "tenant_unknown");
            }

            if (!TenantLifecyclePolicy.AllowsBackgroundJobs(metadata.Status))
            {
                return new JobExecutionResult(false, false, $"tenant_status_{metadata.Status}");
            }

            if (rejectStaleMetadataVersion && metadata.MetadataVersion < workItem.MetadataVersion)
            {
                return new JobExecutionResult(false, false, "stale_metadata_snapshot");
            }

            var context = TenantContext.FromMetadata(
                metadata,
                workItem.CorrelationId,
                isAuthenticated: false,
                _timeProvider.GetUtcNow());

            using (tenantScopeFactory.BeginScope(context))
            {
                await handler(scope.ServiceProvider, workItem.Payload, workItem, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new JobExecutionResult(Executed: true, SkippedDuplicate: false);
        }
        catch
        {
            _processedKeys.TryRemove(dedupKey, out _);
            throw;
        }
    }

    /// <summary>
    /// Fans out a tenant-scoped operation across every active tenant with bounded parallelism.
    /// </summary>
    public async Task<int> FanOutActiveTenantsAsync(
        Func<IServiceProvider, ITenantContext, CancellationToken, Task> perTenantAction,
        int maxDegreeOfParallelism = 4,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(perTenantAction);

        IReadOnlyList<TenantId> activeIds;
        using (var listScope = _scopeFactory.CreateScope())
        {
            var store = listScope.ServiceProvider.GetRequiredService<ITenantStore>();
            activeIds = await store.ListActiveIdsAsync(cancellationToken).ConfigureAwait(false);
        }

        var executed = 0;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, maxDegreeOfParallelism),
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(activeIds, options, async (tenantId, ct) =>
        {
            var envelope = new TenantWorkItem<string>(
                Guid.CreateVersion7(),
                tenantId,
                MetadataVersion: 0,
                CorrelationId: Guid.NewGuid().ToString("N"),
                IdempotencyKey: Guid.NewGuid().ToString("N"),
                ActorId: "system-fanout",
                EnqueuedAtUtc: _timeProvider.GetUtcNow(),
                Payload: "fanout");

            var result = await ProcessAsync(
                envelope,
                async (sp, _, _, innerCt) =>
                {
                    var ctx = sp.GetRequiredService<ITenantContextAccessor>().Required;
                    await perTenantAction(sp, ctx, innerCt).ConfigureAwait(false);
                },
                rejectStaleMetadataVersion: false,
                ct).ConfigureAwait(false);

            if (result.Executed)
            {
                Interlocked.Increment(ref executed);
            }
        }).ConfigureAwait(false);

        return executed;
    }
}

public static class BackgroundJobsServiceCollectionExtensions
{
    public static IServiceCollection AddMultiTenantBackgroundJobs(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<TenantWorkItemProcessor>();
        return services;
    }
}
