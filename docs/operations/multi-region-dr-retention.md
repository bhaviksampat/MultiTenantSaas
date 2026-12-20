# MultiTenantSaas Operational Runbook (Multi-Region, Migrations, DR, Retention & SemVer)

## 1. Multi-Region Routing & Metadata Consistency
- Each `TenantStorageDescriptor` carries an explicit `Region` field designating the tenant's home data-residency region.
- Edge routers direct tenant requests to the tenant's home region; cross-region requests fail closed or proxy securely to the home region.
- Security-sensitive metadata (`Status`, `IsolationMode`, `MetadataVersion`) uses bounded short TTL + distributed invalidation bus + version-monotonic caching so missed pub/sub events converge automatically.

## 2. Schema & Data Migrations (Expand-and-Contract)
- Prefer **expand-and-contract** migrations across all isolation modes (`SharedDatabase`, `SchemaPerTenant`, `DatabasePerTenant`).
- **Rollback limitations:** Destructive column/table drops are executed only in a subsequent release after old application versions drain. Keep backups prior to irreversible steps.
- Run per-tenant/per-schema migrations with bounded concurrency to avoid locking or exhausting connection pools.

## 3. Disaster Recovery (Per-Tenant Backup & PITR)
- **`DatabasePerTenant`:** Native point-in-time restore (PITR) per tenant database directly meets strict RPO/RTO requirements.
- **`SchemaPerTenant` / `SharedDatabase`:** Maintain periodic logical export jobs scoped by `TenantId` + full DB PITR restored into an isolated scratch instance for selective tenant recovery.

## 4. Data Retention, Offboarding & Deletion
- Follow the 8-state lifecycle: `Active → Offboarding → Archived` (data-plane access blocked immediately on entering `Offboarding`).
- During the configured retention window, tenant records remain immutable for legal/audit holds.
- Final purge deletes DB rows/schema/database, invalidates all cache keys (`InvalidateTenant`), and emits a final tamper-chained `TenantAuditEvent`.

## 5. NuGet Packaging, Public API Compatibility & SemVer
- `MultiTenantSaas.Abstractions` is versioned conservatively with **zero external dependencies**.
- Breaking changes to public contracts (`ITenantContext`, `ITenantResolver`, `ITenantAuthorizationService`, `TenantId`, `TenantSlug`, `ITenantWorkItem<T>`) require a **major** SemVer bump.
- Additive features require a **minor** bump; security/bug fixes require a **patch** bump.
- Run `PublicApiAnalyzers` / `ApiCompat` in CI before publishing NuGet packages to catch accidental breaking surface changes.
