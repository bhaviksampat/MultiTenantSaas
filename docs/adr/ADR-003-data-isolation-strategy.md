# ADR-003: Data Isolation Strategy (SQLite + SQL Server)

- **Status:** Accepted (Frozen v3 Baseline)
- **Date:** 2026-12-20

## Context
Relying solely on a single ORM filter or `SaveChangesInterceptor` fails under soft-delete filter disabling, detached entity updates, bulk operations (`ExecuteUpdate`/`ExecuteDelete`), raw SQL, and schema-per-tenant model-cache growth. Additionally, database-level Row-Level Security (RLS) semantics differ materially between **SQL Server** and **PostgreSQL**, and **SQLite** has no native RLS engine.

## Decision
1. **Storage abstraction:**
   - `ITenantStorageProvider` separates tenant storage resolution (`SharedDatabase`, `SchemaPerTenant`, `DatabasePerTenant`) from EF Core configuration.
2. **EF Core 10 Named Query Filters:**
   - Separate `"TenantFilter"` and `"SoftDeleteFilter"` so disabling soft-delete never disables tenant isolation.
   - Disabling `"TenantFilter"` requires an active, authorized, audited `BypassGrant`.
3. **Mutation, detached & bulk operation boundaries:**
   - `SaveChangesInterceptor` auto-stamps `TenantId` on inserts and validates both tracked and detached entities against the active `ITenantContext`.
   - `ExecuteUpdate` and `ExecuteDelete` bypass `SaveChangesInterceptor`; supported bulk operations must go through tenant-enforced helper APIs that append explicit tenant predicates and rely on DB-level RLS where available.
4. **Raw SQL policy (no false guarantees):**
   - We do **not** claim universal runtime raw SQL protection from EF interceptors or Roslyn analyzers.
   - **SQL Server:** Native **Row-Level Security (`CREATE SECURITY POLICY`)** using an inline table-valued predicate function reading `SESSION_CONTEXT(N'tenant_id')` (set via `sp_set_session_context @key = N'tenant_id', @value = @tenantId, @read_only = 1`).
     - *Important distinction from PostgreSQL `SET LOCAL`:* SQL Server's `SESSION_CONTEXT` is **connection-scoped**, not transaction-scoped. Therefore:
       - Marking `@read_only = 1` prevents tampering within the session/request.
       - Runtime connections **must** open/reset cleanly (relying on SQL Server connection pooling `sp_reset_connection` AND explicit tenant context assignment on every connection open/acquire, never reusing a pooled connection without setting/verifying context).
       - Runtime SQL logins/roles must **not** be `db_owner`, `sysadmin`, or hold unapproved `ALTER ANY SECURITY POLICY` privileges.
       - Missing/null `SESSION_CONTEXT(N'tenant_id')` fails closed (predicate returns 0 rows / blocks writes).
   - **SQLite:** Used for fast local development and unit/integration testing; lacks native RLS, so enforcement is at the EF Core filter/interceptor/bulk-wrapper layer and explicitly documented as non-RLS.
   - **Future PostgreSQL provider:** Will use transaction-scoped `SET LOCAL app.current_tenant` with mandatory active-transaction enforcement and non-owner/non-`BYPASSRLS` roles.
5. **Controlled EF Core model lifecycle (no premature custom LRU eviction):**
   - `IModelCacheKeyFactory` defines model identity, not safe eviction.
   - We enforce strict schema identifier allowlisting/validation and bounded model cardinality, and benchmark actual model memory & compile costs in Phase 3 before deciding whether any custom caching mechanism is warranted.
6. **Database connection pool budgets:**
   - Enforce both **global** and **per-tenant** pool limits and acquisition timeouts for `DatabasePerTenant` workloads to prevent noisy-neighbor pool exhaustion.
7. **UUIDv7 identifiers:**
   - Wrap .NET 10 `Guid.CreateVersion7()` behind `ITenantIdGenerator` for sortable index locality and testability.

## Consequences
- Honest, accurate database-engine security guarantees without pretending SQLite or interceptors enforce arbitrary raw SQL.
- SQL Server RLS pooling tests become mandatory in Phase 3.
