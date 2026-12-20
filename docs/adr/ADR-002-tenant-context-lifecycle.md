# ADR-002: Tenant Context Lifecycle

- **Status:** Accepted (Frozen v3 Baseline)
- **Date:** 2026-12-20

## Context
Ambient `AsyncLocal<T>` state is convenient within a single request execution flow, but it is **not** a security boundary. Mismanaged scopes leak tenant identity across pooled threads, nested operations, or unrelated fire-and-forget tasks.

## Decision
1. **Immutable public contract vs internal mutable lifecycle:**
   - `MultiTenantSaas.Abstractions` exposes only the immutable `ITenantContext` read contract, `ITenantContextAccessor`, and `ITenantScopeFactory`.
   - The mutable LIFO scope stack (`TenantContextScopeManager`) lives **exclusively inside `MultiTenantSaas.Core`**.
2. **LIFO nested scopes & safe cleanup:**
   - Scopes form a linked stack stored in `AsyncLocal<ScopeFrame?>`.
   - Disposing a scope restores the exact prior frame.
   - Disposing an outer frame while an inner frame is still active throws `InvalidOperationException` (LIFO invariant protection) rather than silently corrupting context.
   - Double disposal is an idempotent no-op.
3. **Fail-closed reads:**
   - `ITenantContextAccessor.Required` throws `TenantContextMissingException` when no valid context is active.
4. **No reliance on `AsyncLocal` for background jobs:**
   - Async/queued work **must** serialize an explicit `ITenantWorkItem<T>` envelope containing `JobId`, `TenantId`, `MetadataVersion`, `CorrelationId`, `IdempotencyKey`, `ActorId`, `EnqueuedAtUtc`, and `Payload`.
   - Workers execute inside a fresh `IServiceScope`, validate current tenant status & metadata version, and explicitly establish a new immutable `ITenantContext` for the job duration.
5. **Unrelated fire-and-forget tasks:**
   - `TenantContextScopeManager` provides explicit suppression helpers so unrelated background tasks do not accidentally inherit ambient tenant context via `ExecutionContext` flow.

## Consequences
- Zero hidden context mutations outside `Core`.
- Nested scopes behave deterministically even when exceptions unwind the stack.
- Queue/outbox payloads remain auditable, idempotent, and debuggable.
