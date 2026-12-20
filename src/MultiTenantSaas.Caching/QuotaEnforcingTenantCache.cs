using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Caching;

/// <summary>
/// Options enforcing explicit per-tenant cache quotas measured in BOTH entry count and serialized byte size (ADR-005).
/// </summary>
public sealed class TenantCacheOptions
{
    public int DefaultMaxEntriesPerTenant { get; set; } = 500;
    public long DefaultMaxBytesPerTenant { get; set; } = 4 * 1024 * 1024; // 4 MiB
    public TimeSpan DefaultTtl { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan MaxTtl { get; set; } = TimeSpan.FromMinutes(15);
}

public sealed record TenantCacheUsage(int EntryCount, long SerializedBytes);

public sealed class TenantCacheQuotaExceededException(TenantId tenantId, string message)
    : InvalidOperationException(message)
{
    public TenantId TenantId { get; } = tenantId;
}

/// <summary>
/// Broadcasts tenant cache &amp; metadata invalidation events across multiple application instances.
/// </summary>
public interface ITenantInvalidationBus
{
    event Action<TenantId, TenantSlug?, long>? Invalidated;
    void PublishInvalidation(TenantId tenantId, TenantSlug? slug, long newMetadataVersion);
}

/// <summary>
/// In-process pub/sub bus suitable for single-node hosts and multi-instance unit/isolation tests.
/// Production multi-node deployments swap this for Redis Pub/Sub, Service Bus, or Postgres LISTEN/NOTIFY.
/// </summary>
public sealed class InMemoryTenantInvalidationBus : ITenantInvalidationBus
{
    public event Action<TenantId, TenantSlug?, long>? Invalidated;

    public void PublishInvalidation(TenantId tenantId, TenantSlug? slug, long newMetadataVersion) =>
        Invalidated?.Invoke(tenantId, slug, newMetadataVersion);
}

/// <summary>
/// Tenant-isolated cache contract preventing key collisions and noisy-neighbor memory exhaustion.
/// </summary>
public interface ITenantCache
{
    Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default);

    Task StoreAsync<T>(string key, T value, TimeSpan? ttl = null, CancellationToken cancellationToken = default);

    bool TryGet<T>(string key, out T? value);

    void Remove(string key);

    void InvalidateTenant(TenantId tenantId);

    TenantCacheUsage GetUsage(TenantId tenantId);
}

/// <summary>
/// Quota-enforcing tenant cache using namespaced versioned keys (<c>t:{tenantId}:v{version}:{key}</c>),
/// bounded TTL, explicit entry-count + serialized-byte accounting, and distributed invalidation bus hooks.
/// </summary>
public sealed class QuotaEnforcingTenantCache : ITenantCache, IDisposable
{
    private readonly ITenantContextAccessor _contextAccessor;
    private readonly ITenantMetadataCache _metadataCache;
    private readonly ITenantInvalidationBus _invalidationBus;
    private readonly TenantCacheOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<TenantId, TenantPartition> _partitions = new();

    public QuotaEnforcingTenantCache(
        ITenantContextAccessor contextAccessor,
        ITenantMetadataCache metadataCache,
        ITenantInvalidationBus invalidationBus,
        TenantCacheOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(contextAccessor);
        ArgumentNullException.ThrowIfNull(metadataCache);
        ArgumentNullException.ThrowIfNull(invalidationBus);
        _contextAccessor = contextAccessor;
        _metadataCache = metadataCache;
        _invalidationBus = invalidationBus;
        _options = options ?? new TenantCacheOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _invalidationBus.Invalidated += OnExternalInvalidation;
    }

    public static string BuildKey(TenantId tenantId, long metadataVersion, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return $"t:{tenantId}:v{metadataVersion}:{key.Trim()}";
    }

    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (TryGet<T>(key, out var existing))
        {
            return existing!;
        }

        var value = await factory(cancellationToken).ConfigureAwait(false);
        await StoreAsync(key, value, ttl, cancellationToken).ConfigureAwait(false);
        return value;
    }

    public Task StoreAsync<T>(string key, T value, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
    {
        var context = _contextAccessor.Required;
        var namespacedKey = BuildKey(context.TenantId, context.MetadataVersion, key);
        var serialized = JsonSerializer.SerializeToUtf8Bytes(value);
        var effectiveTtl = ttl ?? _options.DefaultTtl;
        if (effectiveTtl <= TimeSpan.Zero || effectiveTtl > _options.MaxTtl)
        {
            effectiveTtl = _options.MaxTtl;
        }

        var expiresAt = _timeProvider.GetUtcNow().Add(effectiveTtl);
        var partition = _partitions.GetOrAdd(context.TenantId, _ => new TenantPartition());

        lock (partition.Gate)
        {
            partition.PurgeExpired(_timeProvider.GetUtcNow());

            long existingSize = partition.Entries.TryGetValue(namespacedKey, out var previous) ? previous.Payload.Length : 0;
            var projectedCount = previous is null ? partition.Entries.Count + 1 : partition.Entries.Count;
            var projectedBytes = partition.TotalBytes - existingSize + serialized.Length;

            if (projectedCount > _options.DefaultMaxEntriesPerTenant)
            {
                throw new TenantCacheQuotaExceededException(
                    context.TenantId,
                    $"Tenant '{context.TenantId}' exceeded cache entry quota ({_options.DefaultMaxEntriesPerTenant}).");
            }

            if (projectedBytes > _options.DefaultMaxBytesPerTenant)
            {
                throw new TenantCacheQuotaExceededException(
                    context.TenantId,
                    $"Tenant '{context.TenantId}' exceeded cache byte quota ({_options.DefaultMaxBytesPerTenant} bytes).");
            }

            partition.Entries[namespacedKey] = new CacheEntry(serialized, expiresAt);
            partition.TotalBytes = projectedBytes;
        }

        return Task.CompletedTask;
    }

    public bool TryGet<T>(string key, out T? value)
    {
        value = default;
        var context = _contextAccessor.Required;
        var namespacedKey = BuildKey(context.TenantId, context.MetadataVersion, key);

        if (!_partitions.TryGetValue(context.TenantId, out var partition))
        {
            return false;
        }

        byte[]? payload = null;
        lock (partition.Gate)
        {
            if (partition.Entries.TryGetValue(namespacedKey, out var entry))
            {
                if (entry.ExpiresAtUtc <= _timeProvider.GetUtcNow())
                {
                    partition.Entries.Remove(namespacedKey);
                    partition.TotalBytes -= entry.Payload.Length;
                }
                else
                {
                    payload = entry.Payload;
                }
            }
        }

        if (payload is null)
        {
            return false;
        }

        value = JsonSerializer.Deserialize<T>(payload);
        return true;
    }

    public void Remove(string key)
    {
        var context = _contextAccessor.Required;
        var namespacedKey = BuildKey(context.TenantId, context.MetadataVersion, key);
        if (!_partitions.TryGetValue(context.TenantId, out var partition))
        {
            return;
        }

        lock (partition.Gate)
        {
            if (partition.Entries.Remove(namespacedKey, out var removed))
            {
                partition.TotalBytes -= removed.Payload.Length;
            }
        }
    }

    public void InvalidateTenant(TenantId tenantId)
    {
        if (_partitions.TryRemove(tenantId, out var partition))
        {
            lock (partition.Gate)
            {
                partition.Entries.Clear();
                partition.TotalBytes = 0;
            }
        }

        _metadataCache.Invalidate(tenantId);
    }

    public TenantCacheUsage GetUsage(TenantId tenantId)
    {
        if (!_partitions.TryGetValue(tenantId, out var partition))
        {
            return new TenantCacheUsage(0, 0);
        }

        lock (partition.Gate)
        {
            partition.PurgeExpired(_timeProvider.GetUtcNow());
            return new TenantCacheUsage(partition.Entries.Count, partition.TotalBytes);
        }
    }

    public void Dispose() => _invalidationBus.Invalidated -= OnExternalInvalidation;

    private void OnExternalInvalidation(TenantId tenantId, TenantSlug? slug, long newMetadataVersion)
    {
        InvalidateTenant(tenantId);
        _metadataCache.Invalidate(tenantId, slug);
    }

    private sealed record CacheEntry(byte[] Payload, DateTimeOffset ExpiresAtUtc);

    private sealed class TenantPartition
    {
        public object Gate { get; } = new();
        public Dictionary<string, CacheEntry> Entries { get; } = new(StringComparer.Ordinal);
        public long TotalBytes { get; set; }

        public void PurgeExpired(DateTimeOffset now)
        {
            List<string>? expired = null;
            foreach (var (key, entry) in Entries)
            {
                if (entry.ExpiresAtUtc <= now)
                {
                    expired ??= [];
                    expired.Add(key);
                }
            }

            if (expired is null)
            {
                return;
            }

            foreach (var key in expired)
            {
                if (Entries.Remove(key, out var removed))
                {
                    TotalBytes -= removed.Payload.Length;
                }
            }
        }
    }
}

public static class CachingServiceCollectionExtensions
{
    public static IServiceCollection AddMultiTenantCaching(
        this IServiceCollection services,
        Action<TenantCacheOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new TenantCacheOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<ITenantInvalidationBus, InMemoryTenantInvalidationBus>();
        services.TryAddSingleton<ITenantCache, QuotaEnforcingTenantCache>();
        return services;
    }
}
