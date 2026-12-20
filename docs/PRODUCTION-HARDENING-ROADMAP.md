# MultiTenantSaas — Production Hardening Roadmap

> **Tracking Separation:** These items are **independent** of the accepted `1.0.2-demo.1` NuGet Consumer Demo Suite (all 6 gates passed, 95/95 automated tests). Complete these before deploying a live production SaaS system.

## Priority 1 — Identity, Trust & Audit Durability
- [ ] **External OIDC Identity Provider** (Entra ID / Auth0 / Keycloak): replace `/demo/auth/token` ephemeral HS256 issuers with asymmetric RS256/ES256 tokens, JWKS rotation, and short-lived access tokens.
- [ ] **Package `1.0.3` JWT claim compatibility:** support standard `"tid"` *and* WS-Fed `http://schemas.microsoft.com/identity/claims/tenantid` alias in `JwtClaimTenantCandidateSource` (and bump version immutably with full regression run).
- [ ] **Independent external audit head anchoring:** implement production `IAuditHeadAnchorProvider` backed by write-once immutable storage (Azure Immutable Blob, AWS S3 Object Lock / QLDB, or RFC 3161 TSA).
- [ ] **Durable append-only audit sink:** enforce database-level `DENY UPDATE, DELETE` on audit tables for runtime roles.

## Priority 2 — Distributed Coordination & Persistence
- [ ] **Distributed outbox leases:** replace single-node `_dispatchLock` with multi-node transactional lease claiming (`UPDLOCK, READPAST` on SQL Server / `FOR UPDATE SKIP LOCKED` on PostgreSQL).
- [ ] **Distributed invalidation backplane:** replace `InMemoryTenantInvalidationBus` with Redis Pub/Sub, Azure Service Bus, or Kafka with dead-letter monitoring.
- [ ] **Distributed locking & idempotency:** replace `InMemoryTenantLockProvider` with SQL app locks / Redis Redlock.
- [ ] **Distributed rate limiting:** augment instance-local `PartitionedRateLimiter` with a centralized store (Redis) for multi-replica deployments.
- [ ] **Production DB roles & RLS rollout:** deploy SQL Server (or future PostgreSQL `SET LOCAL` provider) with automated CI verification of `GenerateRoleHardeningVerificationSql`.

## Priority 3 — Operations, Supply Chain & Release Engineering
- [ ] **Secret management & rotation:** integrate Azure Key Vault / AWS Secrets Manager into `ITenantSecretProvider` with automated rotation alerts.
- [ ] **Centralized OpenTelemetry collector:** export traces, structured logs, and bounded-cardinality metrics with SLO alerts on `multitenantsaas.isolation_violations` and `multitenantsaas.provisioning_failures`.
- [ ] **NuGet release hygiene:** add package READMEs, SourceLink, deterministic symbol packages (`.snupkg`), and `PublicApiAnalyzers` / `ApiCompat` baseline checks in CI.
- [ ] **Backup, PITR & retention automation:** schedule and drill per-tenant restore playbooks per isolation mode.
- [ ] **Multi-region residency routing:** route tenant requests to home regions per `TenantStorageDescriptor.Region`.
