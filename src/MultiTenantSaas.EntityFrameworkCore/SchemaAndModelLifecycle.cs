using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MultiTenantSaas.Abstractions.Exceptions;

namespace MultiTenantSaas.EntityFrameworkCore;

/// <summary>
/// Strictly allowlists schema identifiers to prevent SQL injection and reserved-schema collisions (ADR-003).
/// </summary>
public static partial class TenantSchemaValidator
{
    private static readonly HashSet<string> ReservedSchemas = new(StringComparer.OrdinalIgnoreCase)
    {
        "dbo", "sys", "guest", "information_schema", "public", "pg_catalog", "pg_toast", "master", "tempdb", "msdb", "model"
    };

    [GeneratedRegex("^[a-z][a-z0-9_]{1,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidSchemaRegex();

    public static string Validate(string schemaName)
    {
        if (string.IsNullOrWhiteSpace(schemaName))
        {
            throw new TenantResolutionException("storage.invalid_schema", "Schema name cannot be empty.");
        }

        var normalized = schemaName.Trim().ToLowerInvariant();
        if (!ValidSchemaRegex().IsMatch(normalized) || ReservedSchemas.Contains(normalized))
        {
            throw new TenantResolutionException(
                "storage.invalid_schema",
                $"Schema name '{schemaName}' failed allowlist validation or is reserved.");
        }

        return normalized;
    }
}

/// <summary>
/// Options controlling EF Core model cardinality for Schema-per-Tenant workloads (ADR-003).
/// Note: <see cref="IModelCacheKeyFactory"/> governs model identity, not safe LRU eviction.
/// Benchmark memory/compile costs before raising <see cref="MaxDistinctSchemaModels"/>.
/// </summary>
public sealed class TenantModelCacheOptions
{
    public int MaxDistinctSchemaModels { get; set; } = 128;
}

/// <summary>
/// Controlled model cache key factory for Schema-per-Tenant DbContexts.
/// Enforces bounded model cardinality rather than claiming unsafe arbitrary model eviction (ADR-003).
/// </summary>
public sealed class ControlledTenantModelCacheKeyFactory : IModelCacheKeyFactory
{
    private readonly ConcurrentDictionary<(Type ContextType, string Schema), byte> _seenModels = new();
    private readonly TenantModelCacheOptions _options;

    public ControlledTenantModelCacheKeyFactory(TenantModelCacheOptions? options = null)
    {
        _options = options ?? new TenantModelCacheOptions();
    }

    public int TrackedSchemaModelCount => _seenModels.Count;

    public object Create(DbContext context, bool designTime)
    {
        ArgumentNullException.ThrowIfNull(context);

        var rawSchema = (context as ITenantFilteredDbContext)?.CurrentSchema;
        if (string.IsNullOrWhiteSpace(rawSchema))
        {
            return (context.GetType(), string.Empty, designTime);
        }

        var validated = TenantSchemaValidator.Validate(rawSchema);
        var key = (context.GetType(), validated);

        if (!_seenModels.ContainsKey(key))
        {
            if (_seenModels.Count >= _options.MaxDistinctSchemaModels)
            {
                throw new InvalidOperationException(
                    $"Schema-per-tenant model cardinality limit ({_options.MaxDistinctSchemaModels}) reached. " +
                    "Consider transitioning high-volume tenants to DatabasePerTenant isolation (ADR-003).");
            }

            _seenModels.TryAdd(key, 0);
        }

        return (context.GetType(), validated, designTime);
    }
}
