# MultiTenantSaas — Security Model, Guarantees & Limitations

## 1. Defense-in-Depth Guarantees
1. **Compile-time:** Roslyn analyzers (`MT001`–`MT004`) and NetArchTest layer-boundary rules.
2. **HTTP boundary:** Mandatory 8-step order (`Authenticate → Extract → Resolve → Validate Status → Authoritative Conflict Check → Authorize → Establish Immutable Context → Execute & Dispose`). Missing/invalid/unauthorized requests **fail closed**.
3. **Ambient context safety:** `ITenantContext` is immutable; mutable LIFO `AsyncLocal` scope stack is `internal` to `MultiTenantSaas.Core`; out-of-order disposal throws; double-dispose is idempotent; fire-and-forget suppression helpers prevent unintended context inheritance.
4. **ORM isolation (EF Core 10):**
   - Separate Named Query Filters (`"TenantFilter"` vs `"SoftDeleteFilter"`).
   - `SaveChangesInterceptor` stamps inserts and blocks tracked/detached cross-tenant mutations.
   - `MultiTenantDbContextBase` locks tenant identity for the `DbContext` lifetime (prevents tenant switching and stale context-pool reuse).
   - Explicit bulk wrappers (`ExecuteUpdateForTenantAsync` / `ExecuteDeleteForTenantAsync`).
5. **Database-level RLS (SQL Server):**
   - `SqlServerRlsPolicyGenerator` creates fail-closed `FILTER` and `BLOCK` predicates using `SESSION_CONTEXT(N'tenant_id')` with `@read_only = 1`.
   - `SqlServerSessionContextInterceptor` sets context on connection open and rejects mismatched open-connection reuse.
   - Runtime SQL roles **must not** be `sysadmin`, `db_owner`, or hold `ALTER ANY SECURITY POLICY`.
6. **Async boundaries:** Explicit `TenantWorkItem<T>` envelopes (`JobId`, `TenantId`, `MetadataVersion`, `CorrelationId`, `IdempotencyKey`, `ActorId`) with execution-time authoritative tenant validation and durable DB-unique idempotency.
7. **Observability:** `tenant.id` appears on traces/logs only — **never** as an OpenTelemetry metric dimension.

## 2. Threat Model & Explicit Limitations
- **Raw SQL is NOT universally protected by EF interceptors or Roslyn analyzers.** Database-level RLS is required on relational engines for raw SQL defense-in-depth.
- **SQLite has NO native RLS.** Use SQLite only for fast local tests / app-level verification — never claim DB-level RLS enforcement on SQLite.
- **`IModelCacheKeyFactory` controls model identity, NOT safe LRU eviction.** Schema-per-tenant uses controlled model cardinality (`MaxDistinctSchemaModels`); high-density tenants should move to `DatabasePerTenant`.
- **SQL Server `SESSION_CONTEXT` vs PostgreSQL `SET LOCAL`:** `SESSION_CONTEXT` is connection-scoped (mitigated via `@read_only = 1`, pool reset `sp_reset_connection`, and open-connection binding checks). PostgreSQL `SET LOCAL` (future provider) is transaction-scoped.
- **Same-machine audit anchor files are dev demos only.** True tamper-evidence against a host-level attacker requires an independent write-once `IAuditHeadAnchorProvider`.
- **Cache invalidation webhooks are NOT the security boundary.** Strict writes must verify authoritative tenant state and fail closed on outage/mismatch.
- **Control Plane / Data Plane separation:** Deploy Control Plane independently with isolated credentials, DB role, and network boundary. Never co-host admin privileges inside Data Plane APIs.

## 3. SQL Server RLS Setup Checklist
1. Execute batches from `SqlServerRlsPolicyGenerator.GenerateSecurityPolicyBatches("dbo", "YourTable")`.
2. Create a dedicated runtime role with DML grants only (`SELECT`, `INSERT`, `UPDATE`, `DELETE`).
3. Run `SqlServerRlsPolicyGenerator.GenerateRoleHardeningVerificationSql("your_runtime_role")` in CI/CD deployment checks.
4. Register `UseMultiTenantSaas(sp, enableSqlServerSessionContextRls: true)`.
5. Verify connection-pool reuse under `Max Pool Size=1` in integration tests.
