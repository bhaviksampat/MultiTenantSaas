using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Core.Options;

namespace MultiTenantSaas.Core.Metadata;

/// <summary>
/// Thread-safe, bounded-TTL, version-aware in-memory metadata cache with explicit invalidation.
/// Short bounded TTL provides safe convergence when a distributed invalidation event is missed (ADR-005).
/// </summary>
public sealed class InMemoryTenantMetadataCache : ITenantMetadataCache
{
    private readonly ConcurrentDictionary<TenantId, CacheEntry> _byId = new();
    private readonly ConcurrentDictionary<TenantSlug, TenantId> _slugIndex = new();
    private readonly MultiTenantSaasCoreOptions _options;
    private readonly TimeProvider _timeProvider;

    public InMemoryTenantMetadataCache(
        IOptions<MultiTenantSaasCoreOptions> options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool TryGetById(TenantId tenantId, out TenantMetadata? metadata)
    {
        metadata = null;
        if (tenantId.IsEmpty || !_byId.TryGetValue(tenantId, out var entry))
        {
            return false;
        }

        if (entry.ExpiresAtUtc <= _timeProvider.GetUtcNow())
        {
            Invalidate(tenantId, entry.Metadata.TenantSlug);
            return false;
        }

        metadata = entry.Metadata;
        return true;
    }

    public bool TryGetBySlug(TenantSlug slug, out TenantMetadata? metadata)
    {
        metadata = null;
        if (slug.IsEmpty || !_slugIndex.TryGetValue(slug, out var id))
        {
            return false;
        }

        return TryGetById(id, out metadata);
    }

    public void Store(TenantMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        var expiresAt = _timeProvider.GetUtcNow().Add(_options.MetadataCacheTtl);
        _byId.AddOrUpdate(
            metadata.TenantId,
            _ => new CacheEntry(metadata, expiresAt),
            (_, existing) =>
            {
                // Never let a stale version overwrite a newer cached version.
                if (existing.Metadata.MetadataVersion > metadata.MetadataVersion)
                {
                    return existing;
                }

                if (existing.Metadata.TenantSlug != metadata.TenantSlug && !existing.Metadata.TenantSlug.IsEmpty)
                {
                    _slugIndex.TryRemove(existing.Metadata.TenantSlug, out _);
                }

                return new CacheEntry(metadata, expiresAt);
            });

        if (!metadata.TenantSlug.IsEmpty)
        {
            _slugIndex[metadata.TenantSlug] = metadata.TenantId;
        }
    }

    public void Invalidate(TenantId tenantId, TenantSlug? slug = null)
    {
        if (_byId.TryRemove(tenantId, out var removed) && !removed.Metadata.TenantSlug.IsEmpty)
        {
            _slugIndex.TryRemove(removed.Metadata.TenantSlug, out _);
        }

        if (slug is { IsEmpty: false } explicitSlug)
        {
            _slugIndex.TryRemove(explicitSlug, out _);
        }
    }

    private sealed record CacheEntry(TenantMetadata Metadata, DateTimeOffset ExpiresAtUtc);
}
