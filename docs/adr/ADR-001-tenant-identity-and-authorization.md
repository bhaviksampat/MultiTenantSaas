# ADR-001: Tenant Identity & Authorization

- **Status:** Accepted (Frozen v3 Baseline)
- **Date:** 2026-12-20

## Context
Conflating tenant resolution ("which tenant was requested?") with tenant authorization ("is this caller allowed to act in that tenant?") is the root cause of header-spoofing, subdomain-hijacking, and cross-tenant privilege-escalation bugs. Running tenant status checks before authentication also leaks tenant metadata and trusts unverified identity hints.

## Decision
1. **Strict separation of concerns:**
   - `ITenantResolver` extracts candidate identifiers with explicit `TrustLevel` (`Authoritative` or `Hint`) and returns a `TenantResolutionResult`. It **never** grants access or establishes an authorized `ITenantContext`.
   - `ITenantAuthorizationService` evaluates the authenticated `TenantPrincipalContext`, the resolved `TenantMetadata`, and *all* observed candidates against `TenantTrustPolicy`.
2. **Mandatory 8-step logical pipeline order** (enforced in `MultiTenantSaas.AspNetCore`):
   1. Authenticate request (`UseAuthentication()`).
   2. Extract preliminary tenant candidates.
   3. Resolve tenant identity.
   4. Validate tenant existence and 8-state lifecycle status.
   5. **Detect authoritative identity conflicts** (explicitly before authorization; both steps remain mandatory).
   6. Authorize principal against requested tenant (multi-tenant membership or platform-admin policy).
   7. Establish immutable `ITenantContext` scope.
   8. Execute endpoint and dispose/restore tenant context in `finally`.
   - Ordering among steps 4, 5, and 6 may be adjusted for information-disclosure policy, but **none** may establish an authorized context prematurely.
   - Preliminary resolution prior to authentication is permitted *only* as an unprivileged lookup (e.g., selecting an OIDC authority) and never sets an authorized context.
3. **API Key identity semantics:**
   - API keys must declare their principal binding type (`TenantCredential`, `ServicePrincipal`, or `UserBound`).
   - Keys are always authoritative for their bound `TenantId`; a caller supplying a conflicting JWT or hint header is rejected (403) + audited.
4. **Public endpoint policy (`[AllowHintTenantResolution]`):**
   - Hint-only access is restricted to explicitly annotated endpoints declaring an intentional policy (default: read-only safe methods `GET`/`HEAD`/`OPTIONS`, anonymous access only).
   - Authenticated requests with hint-only identity are always rejected (403).
3. **Trust policy & conflict matrix:**
   - Two conflicting `Authoritative` sources (e.g., JWT `tid` != API Key tenant): **always reject (403)** + audit + bounded metric.
   - Single `Authoritative` source + conflicting `Hint`: **reject (403)** + audit + metric unless an explicit platform-admin switch policy permits and validates membership.
   - `Hint` only on an authenticated endpoint: **reject (401/403)** (fail closed).
   - `Hint` only on an explicitly annotated public endpoint: permitted only with explicit read-only/public policy.
   - Any malformed/unparseable identifier: **reject (400/403)** — never fall back to another candidate or default tenant.
   - Missing on any non-global endpoint: **fail closed (400/404)**.
4. **Multi-tenant users & platform admins:**
   - Principals carry an explicit `AuthorizedTenants` set; belonging to Tenant A and Tenant B grants access **only** to the single tenant selected and authorized for the current request.
   - Platform admins are distinct identities and still require explicit bypass grants (`ADR-004`) for cross-tenant operations.

## Consequences
- Zero implicit fallback to a default/global tenant.
- Domain handlers cannot observe an unverified `ITenantContext`.
- Slightly more upfront contract types in `Abstractions`, offset by elimination of spoofing bug classes.
