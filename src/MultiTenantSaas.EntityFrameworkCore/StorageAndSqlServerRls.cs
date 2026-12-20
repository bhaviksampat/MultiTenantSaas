using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Exceptions;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.EntityFrameworkCore;

/// <summary>
/// Default <see cref="ITenantStorageProvider"/> backed by <see cref="ITenantMetadataCache"/> and <see cref="ITenantStore"/>.
/// </summary>
public sealed class DefaultTenantStorageProvider : ITenantStorageProvider
{
    private readonly ITenantStore _store;
    private readonly ITenantMetadataCache _cache;

    public DefaultTenantStorageProvider(ITenantStore store, ITenantMetadataCache cache)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(cache);
        _store = store;
        _cache = cache;
    }

    public async ValueTask<TenantStorageDescriptor> GetStorageDescriptorAsync(
        TenantId tenantId,
        CancellationToken cancellationToken = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new TenantContextMissingException("Cannot resolve storage for an empty TenantId.");
        }

        if (_cache.TryGetById(tenantId, out var cached) && cached is not null)
        {
            return cached.Storage;
        }

        var loaded = await _store.FindByIdAsync(tenantId, cancellationToken).ConfigureAwait(false)
            ?? throw new TenantResolutionException("tenant.unknown", $"Tenant '{tenantId}' was not found.");

        _cache.Store(loaded);
        return loaded.Storage;
    }
}

/// <summary>
/// Options enforcing global and per-tenant database connection budgets (ADR-003, ADR-005).
/// </summary>
public sealed class TenantPoolGovernorOptions
{
    public int GlobalMaxActiveConnections { get; set; } = 100;
    public int PerTenantMaxActiveConnections { get; set; } = 15;
    public TimeSpan AcquisitionTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Enforces global and per-tenant active connection concurrency budgets so a single noisy tenant
/// cannot exhaust shared database connection pools.
/// </summary>
public sealed class TenantConnectionPoolGovernor : IDisposable
{
    private readonly SemaphoreSlim _globalSemaphore;
    private readonly ConcurrentDictionary<TenantId, SemaphoreSlim> _tenantSemaphores = new();
    private readonly TenantPoolGovernorOptions _options;

    public TenantConnectionPoolGovernor(TenantPoolGovernorOptions? options = null)
    {
        _options = options ?? new TenantPoolGovernorOptions();
        _globalSemaphore = new SemaphoreSlim(_options.GlobalMaxActiveConnections, _options.GlobalMaxActiveConnections);
    }

    public async Task<IDisposable> AcquireAsync(TenantId tenantId, int? tenantOverrideLimit = null, CancellationToken cancellationToken = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new TenantContextMissingException("Cannot acquire a pooled connection lease without a valid TenantId.");
        }

        var tenantLimit = Math.Min(tenantOverrideLimit ?? _options.PerTenantMaxActiveConnections, _options.GlobalMaxActiveConnections);
        var tenantSemaphore = _tenantSemaphores.GetOrAdd(tenantId, _ => new SemaphoreSlim(tenantLimit, tenantLimit));

        var acquiredTenant = await tenantSemaphore.WaitAsync(_options.AcquisitionTimeout, cancellationToken).ConfigureAwait(false);
        if (!acquiredTenant)
        {
            throw new TimeoutException($"Per-tenant connection budget ({tenantLimit}) exhausted for tenant '{tenantId}'.");
        }

        var acquiredGlobal = false;
        try
        {
            acquiredGlobal = await _globalSemaphore.WaitAsync(_options.AcquisitionTimeout, cancellationToken).ConfigureAwait(false);
            if (!acquiredGlobal)
            {
                throw new TimeoutException($"Global connection budget ({_options.GlobalMaxActiveConnections}) exhausted.");
            }

            return new PoolLease(_globalSemaphore, tenantSemaphore);
        }
        catch
        {
            if (!acquiredGlobal)
            {
                tenantSemaphore.Release();
            }

            throw;
        }
    }

    public void Dispose()
    {
        _globalSemaphore.Dispose();
        foreach (var sem in _tenantSemaphores.Values)
        {
            sem.Dispose();
        }

        _tenantSemaphores.Clear();
    }

    private sealed class PoolLease(SemaphoreSlim globalSem, SemaphoreSlim tenantSem) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            globalSem.Release();
            tenantSem.Release();
        }
    }
}

/// <summary>
/// Generates fail-closed SQL Server Row-Level Security (RLS) DDL using <c>SESSION_CONTEXT(N'tenant_id')</c>
/// with <c>@read_only = 1</c> (ADR-003).
/// Note: SQL Server <c>SESSION_CONTEXT</c> is connection-scoped (not transaction-scoped like PostgreSQL <c>SET LOCAL</c>),
/// so connections must rely on pool reset (<c>sp_reset_connection</c>) and explicit context assignment on every open.
/// </summary>
public static class SqlServerRlsPolicyGenerator
{
    /// <summary>
    /// Returns executable SQL batches (without <c>GO</c> separators) suitable for ADO.NET / EF Core execution.
    /// </summary>
    public static IReadOnlyList<string> GenerateSecurityPolicyBatches(string schemaName, string tableName, string tenantColumnName = "TenantId")
    {
        var schema = TenantSchemaValidator.Validate(schemaName == "dbo" ? "rls_app" : schemaName);
        if (string.IsNullOrWhiteSpace(tableName) || string.IsNullOrWhiteSpace(tenantColumnName))
        {
            throw new ArgumentException("Table and column names are required.");
        }

        var safeTable = ValidateSqlIdentifier(tableName);
        var safeColumn = ValidateSqlIdentifier(tenantColumnName);
        var safeSchema = schemaName == "dbo" ? "dbo" : schema;

        var functionSql = $"""
            CREATE OR ALTER FUNCTION [{safeSchema}].[fn_TenantAccessPredicate](@TenantId UNIQUEIDENTIFIER)
            RETURNS TABLE
            WITH SCHEMABINDING
            AS
            RETURN SELECT 1 AS fn_access_result
            WHERE
                @TenantId = TRY_CAST(SESSION_CONTEXT(N'tenant_id') AS UNIQUEIDENTIFIER)
                OR TRY_CAST(SESSION_CONTEXT(N'tenant_bypass') AS BIT) = 1;
            """;

        var policySql = $"""
            CREATE SECURITY POLICY [{safeSchema}].[sp_{safeTable}_TenantIsolation]
                ADD FILTER PREDICATE [{safeSchema}].[fn_TenantAccessPredicate]([{safeColumn}])
                    ON [{safeSchema}].[{safeTable}],
                ADD BLOCK PREDICATE [{safeSchema}].[fn_TenantAccessPredicate]([{safeColumn}])
                    ON [{safeSchema}].[{safeTable}] AFTER INSERT,
                ADD BLOCK PREDICATE [{safeSchema}].[fn_TenantAccessPredicate]([{safeColumn}])
                    ON [{safeSchema}].[{safeTable}] AFTER UPDATE,
                ADD BLOCK PREDICATE [{safeSchema}].[fn_TenantAccessPredicate]([{safeColumn}])
                    ON [{safeSchema}].[{safeTable}] BEFORE DELETE
            WITH (STATE = ON);
            """;

        return [functionSql, policySql];
    }

    public static string GenerateSecurityPolicySql(string schemaName, string tableName, string tenantColumnName = "TenantId")
    {
        var batches = GenerateSecurityPolicyBatches(schemaName, tableName, tenantColumnName);
        return $"""
            -- Fail-closed SQL Server RLS predicate (ADR-003)
            -- Runtime DB login MUST NOT be sysadmin, db_owner, or hold ALTER ANY SECURITY POLICY.
            {batches[0]}
            GO

            {batches[1]}
            GO
            """;
    }

    public static string GenerateRoleHardeningVerificationSql(string runtimeRoleName)
    {
        var role = ValidateSqlIdentifier(runtimeRoleName);
        return $"""
            -- Verifies runtime role cannot silently bypass SQL Server RLS (ADR-003)
            IF IS_ROLEMEMBER('db_owner', '{role}') = 1
                OR IS_SRVROLEMEMBER('sysadmin', '{role}') = 1
                OR EXISTS (
                    SELECT 1 FROM sys.database_permissions p
                    INNER JOIN sys.database_principals dp ON p.grantee_principal_id = dp.principal_id
                    WHERE dp.name = '{role}' AND p.permission_name = 'ALTER ANY SECURITY POLICY' AND p.state IN ('G', 'W')
                )
            BEGIN
                THROW 51000, 'Runtime DB role holds forbidden RLS-bypassing privileges.', 1;
            END;
            """;
    }

    private static string ValidateSqlIdentifier(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 128 || !trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            throw new ArgumentException($"Invalid SQL identifier '{value}'.", nameof(value));
        }

        return trimmed;
    }
}

/// <summary>
/// EF Core connection interceptor setting SQL Server <c>SESSION_CONTEXT</c> on every connection open
/// with <c>@read_only = 1</c> to prevent mid-request tampering (ADR-003).
/// Also tracks the bound identity per open <see cref="DbConnection"/> so reusing an already-open
/// connection across a different tenant fails closed instead of silently running with stale context.
/// </summary>
public sealed class SqlServerSessionContextInterceptor : DbConnectionInterceptor
{
    private readonly ITenantContextAccessor _tenantContextAccessor;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbConnection, BoundContextMarker> _boundConnections = new();

    public SqlServerSessionContextInterceptor(ITenantContextAccessor tenantContextAccessor)
    {
        ArgumentNullException.ThrowIfNull(tenantContextAccessor);
        _tenantContextAccessor = tenantContextAccessor;
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ApplySessionContext(connection);
        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await ApplySessionContextAsync(connection, cancellationToken).ConfigureAwait(false);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken).ConfigureAwait(false);
    }

    public override void ConnectionClosed(DbConnection connection, ConnectionEndEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _boundConnections.Remove(connection);
        base.ConnectionClosed(connection, eventData);
    }

    public override Task ConnectionClosedAsync(DbConnection connection, ConnectionEndEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _boundConnections.Remove(connection);
        return base.ConnectionClosedAsync(connection, eventData);
    }

    /// <summary>
    /// Verifies an already-open connection is bound to the exact current tenant context.
    /// Fails closed on any mismatch (e.g., connection opened before switching tenant scope).
    /// </summary>
    public void EnsureConnectionMatchesCurrentContext(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var current = _tenantContextAccessor.Current;
        if (!_boundConnections.TryGetValue(connection, out var bound))
        {
            if (current is not null)
            {
                throw new TenantAuthorizationException(
                    "tenant.unbound_connection",
                    "Database connection was opened without establishing SESSION_CONTEXT for the active tenant.",
                    isSecurityViolation: true);
            }

            return;
        }

        if (current is null || bound.TenantId != current.TenantId || bound.IsBypass != current.IsBypassActive)
        {
            throw new TenantAuthorizationException(
                "tenant.connection_context_mismatch",
                "Attempted to reuse an open SQL Server connection bound to a different tenant context.",
                isSecurityViolation: true);
        }
    }

    private void ApplySessionContext(DbConnection connection)
    {
        var current = _tenantContextAccessor.Current;
        if (current is null)
        {
            // Fail closed: leave SESSION_CONTEXT null so RLS returns 0 rows and blocks writes.
            _boundConnections.Remove(connection);
            return;
        }

        using var cmd = connection.CreateCommand();
        ConfigureCommand(cmd, current);
        cmd.ExecuteNonQuery();
        _boundConnections.AddOrUpdate(connection, new BoundContextMarker(current.TenantId, current.IsBypassActive));
    }

    private async Task ApplySessionContextAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var current = _tenantContextAccessor.Current;
        if (current is null)
        {
            _boundConnections.Remove(connection);
            return;
        }

        await using var cmd = connection.CreateCommand();
        ConfigureCommand(cmd, current);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _boundConnections.AddOrUpdate(connection, new BoundContextMarker(current.TenantId, current.IsBypassActive));
    }

    private sealed record BoundContextMarker(TenantId TenantId, bool IsBypass);

    private static void ConfigureCommand(DbCommand cmd, ITenantContext context)
    {
        cmd.CommandType = CommandType.Text;
        if (context.IsBypassActive)
        {
            cmd.CommandText = "EXEC sys.sp_set_session_context @key = N'tenant_bypass', @value = 1, @read_only = 1;";
            return;
        }

        cmd.CommandText = "EXEC sys.sp_set_session_context @key = N'tenant_id', @value = @tenantId, @read_only = 1;";
        var param = cmd.CreateParameter();
        param.ParameterName = "@tenantId";
        param.DbType = DbType.Guid;
        param.Value = context.TenantId.Value;
        cmd.Parameters.Add(param);
    }
}
