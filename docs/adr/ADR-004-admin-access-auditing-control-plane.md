# ADR-004: Administrative Access, Auditing & Control Plane

- **Status:** Accepted (Frozen v3 Baseline)
- **Date:** 2026-12-20

## Context
Cross-tenant administrative access ("break-glass") and Control Plane operations carry the highest blast radius in a multi-tenant SaaS system. An audit interface alone does not guarantee durable records, and co-deploying Control Plane privileges with Data Plane workloads widens compromise impact.

## Decision
1. **Break-glass cross-tenant bypass:**
   - Requires explicit `IBypassAuthorizationService` authorization, non-empty `Reason`, named `ActorId`, bounded expiration (`ExpiresAt`), optional scoped `TargetTenants`, and `CorrelationId`.
   - Expired grants are immediately rejected before scope activation.
2. **Durable & tamper-evident auditing:**
   - Every security-sensitive event (conflict rejection, unauthorized access, bypass start/end, lifecycle transition, provisioning failure) emits a structured `TenantAuditEvent`.
   - Each event carries `PreviousEventHash` support (SHA-256 chain) inside `TenantAuditDispatcher` for tamper-evidence.
   - Explicit `AuditFailurePolicy`:
     - `FailClosed` (default for bypasses and high-sensitivity ops): aborts the operation with `TenantAuditPersistenceException` if persistence fails.
     - `BufferAndAlert`: buffers briefly with critical logging when availability is explicitly prioritized over strict blocking.
   - **Operations requiring synchronous durable audit confirmation before returning success:**
     - Cross-tenant break-glass `BypassGrant` issuance.
     - Tenant lifecycle status transitions (`Suspend`, `ReadOnly`, `Offboarding`, `Archive`, reactivation).
     - Tenant provisioning completion & failure outcomes.
     - Authoritative identity conflict rejections (`tenant.authoritative_conflict` / `tenant.identity_conflict`).
3. **Control Plane / Data Plane separation:**
   - `MultiTenantSaas.ControlPlane` is optional and designed for **independent deployment** with separate service identities, credentials, and database permissions.
   - Data Plane services have **no** network/IAM/credential path to assume Control Plane admin privileges.

## Consequences
- Every cross-tenant read/write is attributable, time-bounded, and auditable.
- Compromising a Data Plane API node cannot grant Control Plane provisioning or cross-tenant admin rights.
