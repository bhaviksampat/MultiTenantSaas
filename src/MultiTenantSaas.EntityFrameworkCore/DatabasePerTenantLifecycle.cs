using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.EntityFrameworkCore;

/// <summary>
/// Resolves tenant-specific secrets (connection strings, credentials) supporting versioned secret rotation.
/// </summary>
public interface ITenantSecretProvider
{
    ValueTask<string> GetSecretAsync(string secretReference, CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves and manages bounded, rotatable database connection descriptors for <see cref="IsolationMode.DatabasePerTenant"/> (ADR-003).
/// </summary>
public interface ITenantConnectionResolver
{
    ValueTask<string> ResolveConnectionStringAsync(TenantId tenantId, CancellationToken cancellationToken = default);
    void InvalidateConnection(TenantId tenantId);
    int EvictIdle(TimeSpan maxIdle);
    int CachedTenantCount { get; }
}

/// <summary>
/// Bounded, idle-evicting, secret-rotation-aware connection string resolver for Database-per-Tenant workloads.
/// </summary>
public sealed class TenantConnectionLifecycleManager : ITenantConnectionResolver
{
    private readonly ITenantStorageProvider _storageProvider;
    private readonly ITenantSecretProvider _secretProvider;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxCachedTenants;
    private readonly TimeSpan _rotationTtl;
    private readonly ConcurrentDictionary<TenantId, ConnectionCacheEntry> _entries = new();

    public TenantConnectionLifecycleManager(
        ITenantStorageProvider storageProvider,
        ITenantSecretProvider secretProvider,
        int maxCachedTenants = 256,
        TimeSpan? rotationTtl = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(storageProvider);
        ArgumentNullException.ThrowIfNull(secretProvider);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCachedTenants);

        _storageProvider = storageProvider;
        _secretProvider = secretProvider;
        _maxCachedTenants = maxCachedTenants;
        _rotationTtl = rotationTtl ?? TimeSpan.FromMinutes(10);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int CachedTenantCount => _entries.Count;

    public async ValueTask<string> ResolveConnectionStringAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        if (_entries.TryGetValue(tenantId, out var existing) && existing.ExpiresAtUtc > now)
        {
            existing.Touch(now);
            return existing.ConnectionString;
        }

        var descriptor = await _storageProvider.GetStorageDescriptorAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(descriptor.SecretReference))
        {
            throw new InvalidOperationException($"Tenant '{tenantId}' has no SecretReference configured for DatabasePerTenant isolation.");
        }

        var connectionString = await _secretProvider.GetSecretAsync(descriptor.SecretReference, cancellationToken)
            .ConfigureAwait(false);

        // Enforce strict upper bound by evicting the least-recently-used entry when full.
        while (_entries.Count >= _maxCachedTenants && !_entries.ContainsKey(tenantId))
        {
            var oldest = _entries.OrderBy(kv => kv.Value.LastAccessedUtc).FirstOrDefault();
            if (oldest.Key.IsEmpty)
            {
                break;
            }

            _entries.TryRemove(oldest.Key, out _);
        }

        var entry = new ConnectionCacheEntry(connectionString, now.Add(_rotationTtl), now);
        _entries[tenantId] = entry;
        return connectionString;
    }

    public void InvalidateConnection(TenantId tenantId) => _entries.TryRemove(tenantId, out _);

    public int EvictIdle(TimeSpan maxIdle)
    {
        var cutoff = _timeProvider.GetUtcNow().Subtract(maxIdle);
        var evicted = 0;

        foreach (var (tenantId, entry) in _entries)
        {
            if (entry.LastAccessedUtc <= cutoff && _entries.TryRemove(tenantId, out _))
            {
                evicted++;
            }
        }

        return evicted;
    }

    private sealed class ConnectionCacheEntry(string connectionString, DateTimeOffset expiresAtUtc, DateTimeOffset lastAccessedUtc)
    {
        private long _lastAccessedTicks = lastAccessedUtc.UtcTicks;

        public string ConnectionString { get; } = connectionString;
        public DateTimeOffset ExpiresAtUtc { get; } = expiresAtUtc;
        public DateTimeOffset LastAccessedUtc => new(Interlocked.Read(ref _lastAccessedTicks), TimeSpan.Zero);

        public void Touch(DateTimeOffset utcNow) => Interlocked.Exchange(ref _lastAccessedTicks, utcNow.UtcTicks);
    }
}

/// <summary>
/// Orchestrates migrations across active tenants with bounded concurrency and per-tenant failure isolation.
/// </summary>
public sealed class TenantMigrationRunner
{
    public sealed record TenantMigrationReport(int Succeeded, IReadOnlyDictionary<TenantId, Exception> Failures);

    public static async Task<TenantMigrationReport> RunAsync(
        IReadOnlyList<TenantId> tenantIds,
        Func<TenantId, CancellationToken, Task> migrateTenantAsync,
        int maxDegreeOfParallelism = 4,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantIds);
        ArgumentNullException.ThrowIfNull(migrateTenantAsync);

        var succeeded = 0;
        var failures = new ConcurrentDictionary<TenantId, Exception>();

        await Parallel.ForEachAsync(
            tenantIds,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, maxDegreeOfParallelism),
                CancellationToken = cancellationToken
            },
            async (tenantId, ct) =>
            {
                try
                {
                    await migrateTenantAsync(tenantId, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref succeeded);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures[tenantId] = ex;
                }
            }).ConfigureAwait(false);

        return new TenantMigrationReport(succeeded, failures);
    }
}
