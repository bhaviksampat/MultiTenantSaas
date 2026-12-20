# ADR-005: Resource Isolation & Observability

- **Status:** Accepted (Frozen v3 Baseline)
- **Date:** 2026-12-20

## Context
Functional isolation alone does not prevent a single noisy or compromised tenant from exhausting shared cache memory, DB connections, request threads, or telemetry pipelines.

## Decision
1. **Cache isolation & quotas:**
   - Keys are namespaced with tenant ID and metadata version: `t:{tenantId}:v{version}:{key}`.
   - Quotas measure **both entry count and serialized byte size** per tenant.
   - Because `HybridCache` does not guarantee per-tenant eviction quotas out of the box, `MultiTenantSaas.Caching` wraps cache access with explicit quota accounting/partitioning.
2. **Distributed invalidation fallback:**
   - When pub/sub invalidation fails or is missed, security-sensitive metadata (status, tier, isolation mode) relies on short bounded TTL, version verification on critical writes, and periodic reconciliation.
3. **Layered rate & concurrency limits:**
   - Separate limits for **per-tenant**, **per-user**, and **per-endpoint** policies.
   - Clearly distinguish instance-local vs distributed enforcement modes.
4. **OpenTelemetry cardinality policy:**
   - **Never** attach `tenant.id` as an OpenTelemetry **metric** dimension/tag (prevents unbounded time-series cardinality blow-up).
   - Keep `tenant.id` on **traces, structured logs, and audit events**.
   - Metrics use only bounded dimensions: `tenant.tier`, `isolation.mode`, `outcome`, and `violation.type`.

## Consequences
- Shared infrastructure resists noisy-neighbor exhaustion and telemetry billing explosions.
