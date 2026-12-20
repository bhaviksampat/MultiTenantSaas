# ADR-006: Tenant Lifecycle, Provisioning & Operations

- **Status:** Accepted (Frozen v3 Baseline)
- **Date:** 2026-12-20

## Context
Simple `Active / Inactive` flags cannot safely represent asynchronous provisioning, read-only billing grace periods, legal offboarding, failed rollbacks, or concurrent `Suspend` vs `Provisioning` races.

## Decision
1. **8-state `TenantStatus` machine:**
   - `Pending`, `Provisioning`, `Active`, `Suspended`, `ReadOnly`, `Offboarding`, `Archived`, `Failed`.
   - Legal transitions (frozen baseline — recovery from `Failed` and resuming `Offboarding` are explicit product decisions):

     | Current State | Allowed Next States | Reads | Writes | Login / Traffic | Background Jobs |
     |---|---|---|---|---|---|
     | `Pending` | `Provisioning`, `Failed`, `Archived` | No | No | No | No |
     | `Provisioning` | `Active`, `Failed`, `Suspended` | No | No | No | No |
     | `Active` | `Suspended`, `ReadOnly`, `Offboarding` | Yes | Yes | Yes | Yes |
     | `Suspended` | `Active`, `ReadOnly`, `Offboarding` | No | No | No (423) | No |
     | `ReadOnly` | `Active`, `Suspended`, `Offboarding` | Yes | No (403) | Yes (read-only) | No |
     | `Offboarding` | `Archived`, `Failed` | No | No | No (423) | No |
     | `Failed` | `Pending`, `Provisioning`, `Archived` | No | No | No | No |
     | `Archived` | *(None — terminal)* | No | No | No | No |
2. **Provisioning concurrency & safety:**
   - Provisioning uses idempotency keys, distributed locks, bounded retries, and compensating actions on failure.
   - Concurrent `Suspend` during `Provisioning` transitions deterministically via `MetadataVersion` checks so the tenant can never end up both suspended and erroneously promoted to `Active`.
3. **Operational policies (documented and expanded in Phase 5–6):**
   - **Multi-region:** Tenant home-region routing with versioned metadata consistency.
   - **Migrations:** Expand-and-contract rolling orchestration with documented rollback limits.
   - **Disaster recovery:** Per-tenant backup/restore procedures per isolation mode.
   - **Retention:** Offboarding retention windows, deletion verification, and archival rules.

## Consequences
- Eliminates illegal lifecycle transitions and partial-provisioning zombie tenants.
